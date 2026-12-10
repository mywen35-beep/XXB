using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Windows.Inference;

public sealed partial class YoloModel
{
    private static readonly Regex ClassNames = new("""(\d+)\s*:\s*['"]([^'"]+)['"]""");

    public CoastlineObservation ObserveCoastline(CapturedFrame frame, WhiteLineOptions reference, CoastlineOptions options,
        PatrolPreview? preview = null)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return default;

        const int gridWidth = 480, gridHeight = 270;
        var (data, width, height, scale, padX, padY) = Prepare(frame);
        var outputs = model.RunOutputs(data, height, width);
        if (outputs is not [var boxes, var prototypes] || boxes.Rank != 3 || prototypes.Rank != 4)
            throw new InvalidOperationException("海岸模型应提供检测框和原型掩码。");

        var names = ClassNames.Matches(model.Metadata.GetValueOrDefault("names", ""));
        var roles = names.ToDictionary(match => match.Groups[2].Value, match => int.Parse(match.Groups[1].Value),
            StringComparer.OrdinalIgnoreCase);
        if (!FindRole(roles, out var seaId, "haiyang", "sea", "海洋") ||
            !FindRole(roles, out var beachId, "shatan", "beach", "沙滩") ||
            !FindRole(roles, out var dockId, "matou", "dock", "码头") ||
            !roles.Values.Order().SequenceEqual(Enumerable.Range(0, roles.Count)))
            throw new InvalidOperationException("海岸模型必须包含连续编号的海洋、沙滩和码头类别。");

        var channels = prototypes.Dimensions[1];
        var protoHeight = prototypes.Dimensions[2];
        var protoWidth = prototypes.Dimensions[3];
        var endToEnd = bool.TryParse(model.Metadata.GetValueOrDefault("end2end"), out var isEndToEnd) && isEndToEnd;
        var maskStart = endToEnd ? 6 : 4 + roles.Count;
        var features = maskStart + channels;
        var transposed = boxes.Dimensions[1] == features;
        if (!transposed && boxes.Dimensions[2] != features)
            throw new InvalidOperationException("海岸模型输出类别与掩码维度不一致。");
        float At(int row, int column) => transposed ? boxes[0, column, row] : boxes[0, row, column];

        var candidates = new List<CoastBox>();
        var autoReverseSignal = false;
        var count = boxes.Dimensions[transposed ? 2 : 1];
        for (var row = 0; row < count; row++)
        {
            var label = endToEnd ? (int)At(row, 5) : 0;
            var score = At(row, 4);
            if (!endToEnd)
                for (var candidate = 1; candidate < roles.Count; candidate++)
                    if (At(row, 4 + candidate) > score)
                    {
                        label = candidate;
                        score = At(row, 4 + candidate);
                    }
            if (!float.IsFinite(score) || score < options.Confidence / 100f)
                continue;
            var isAutoReverseMarker = options.Direction == CoastlineDirection.Auto && label == 3;
            if (!isAutoReverseMarker && label != seaId && label != beachId && label != dockId)
                continue;
            var x = At(row, 0);
            var y = At(row, 1);
            var w = At(row, 2);
            var h = At(row, 3);
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h))
                continue;
            if (Math.Max(Math.Max(Math.Abs(x), Math.Abs(y)), Math.Max(Math.Abs(w), Math.Abs(h))) <= 2)
            {
                x *= width;
                y *= height;
                w *= width;
                h *= height;
            }
            var left = (endToEnd ? x : x - w / 2) - padX;
            var top = (endToEnd ? y : y - h / 2) - padY;
            var right = (endToEnd ? w : x + w / 2) - padX;
            var bottom = (endToEnd ? h : y + h / 2) - padY;
            var referenceLeft = (left / scale - clientArea.X) * WindowRegion.ReferenceWidth / clientArea.Width;
            var referenceTop = (top / scale - clientArea.Y) * WindowRegion.ReferenceHeight / clientArea.Height;
            var referenceRight = (right / scale - clientArea.X) * WindowRegion.ReferenceWidth / clientArea.Width;
            var referenceBottom = (bottom / scale - clientArea.Y) * WindowRegion.ReferenceHeight / clientArea.Height;
            var box = new CoastBox(row, label, score,
                (float)Math.Clamp(referenceLeft, 0, WindowRegion.ReferenceWidth),
                (float)Math.Clamp(referenceTop, 0, WindowRegion.ReferenceHeight),
                (float)Math.Clamp(referenceRight, 0, WindowRegion.ReferenceWidth),
                (float)Math.Clamp(referenceBottom, 0, WindowRegion.ReferenceHeight));
            if (box.Area > 0)
            {
                if (isAutoReverseMarker)
                    autoReverseSignal = true;
                else
                    candidates.Add(box);
            }
        }

        var masks = new byte[gridWidth * gridHeight];
        using var weights = Mat.FromPixelData(channels, protoHeight * protoWidth, MatType.CV_32FC1, prototypes.ToArray());
        using var empty = new Mat();
        using var logits = new Mat();
        var sampleX = Enumerable.Range(0, gridWidth)
            .Select(x =>
            {
                var frameX = clientArea.X + x * (double)clientArea.Width / gridWidth;
                return Math.Clamp((int)((padX + frameX * scale) * protoWidth / width), 0, protoWidth - 1);
            }).ToArray();
        var sampleY = Enumerable.Range(0, gridHeight)
            .Select(y =>
            {
                var frameY = clientArea.Y + y * (double)clientArea.Height / gridHeight;
                return Math.Clamp((int)((padY + frameY * scale) * protoHeight / height), 0, protoHeight - 1);
            }).ToArray();
        var threshold = Math.Log(options.MaskThreshold / (100d - options.MaskThreshold));
        foreach (var group in candidates.GroupBy(box => box.Label))
        {
            var kept = new List<CoastBox>();
            foreach (var box in group.OrderByDescending(box => box.Score))
            {
                if (kept.Any(other => box.Overlap(other) > .45))
                    continue;
                kept.Add(box);
                var coefficients = Enumerable.Range(0, channels).Select(index => At(box.Row, maskStart + index)).ToArray();
                using var vector = Mat.FromPixelData(1, channels, MatType.CV_32FC1, coefficients);
                Cv2.Gemm(vector, weights, 1, empty, 0, logits);
                logits.GetArray(out float[] values);
                var x0 = Math.Clamp((int)Math.Floor(box.Left * gridWidth / WindowRegion.ReferenceWidth), 0, gridWidth);
                var y0 = Math.Clamp((int)Math.Floor(box.Top * gridHeight / WindowRegion.ReferenceHeight), 0, gridHeight);
                var x1 = Math.Clamp((int)Math.Ceiling(box.Right * gridWidth / WindowRegion.ReferenceWidth), 0, gridWidth);
                var y1 = Math.Clamp((int)Math.Ceiling(box.Bottom * gridHeight / WindowRegion.ReferenceHeight), 0, gridHeight);
                var role = box.Label == seaId ? 1 : box.Label == beachId ? 2 : 4;
                for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                    if (values[sampleY[y] * protoWidth + sampleX[x]] >= threshold)
                        masks[y * gridWidth + x] |= (byte)role;
                if (kept.Count == 40)
                    break;
            }
        }
        var feetX = reference.FeetX / 4;
        var feetY = reference.FeetY / 4;
        if (preview is not null)
            preview.Mask = new(masks, gridWidth, 0, 0, 4, Coastline: true);
        var observation = CoastlineObservation.FromMasks(masks, gridWidth, gridHeight, feetX, feetY,
            options.AllowSeaOnlyNavigation);
        return observation with { AutoReverseSignal = autoReverseSignal };
    }

    private static bool FindRole(Dictionary<string, int> roles, out int label, params string[] aliases)
    {
        foreach (var (name, value) in roles)
            if (aliases.Any(alias => name.EndsWith(alias, StringComparison.OrdinalIgnoreCase)))
            {
                label = value;
                return true;
            }
        label = -1;
        return false;
    }

    private readonly record struct CoastBox(int Row, int Label, float Score, float Left, float Top, float Right, float Bottom)
    {
        public float Area => (Right - Left) * (Bottom - Top);
        public double Overlap(CoastBox other)
        {
            var overlap = Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left)) *
                Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
            return overlap / (Area + other.Area - overlap);
        }
    }
}
