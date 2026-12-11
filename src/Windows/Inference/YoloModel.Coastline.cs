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
        var (seaId, beachId, dockId, markerId, rockId, classCount) = ResolveRoles();

        byte[] masks;
        var autoReverseSignal = false;
        if (outputs is [var semantic] && semantic.Rank == 3)
        {
            // Ultralytics SEM 导出可能直接给出 [1, H, W] 的类别编号图，而不是概率通道。
            (masks, autoReverseSignal) = DecodeSemanticLabels(semantic);
        }
        else if (outputs is [var semanticLogits] && semanticLogits.Rank == 4)
        {
            // 语义分割：单输出 [1, C, H, W]，逐像素 argmax。任务只需要"每个像素属于哪类"，
            // 没有实例概念，省掉 NMS 与掩码系数合成，是海岸场景最轻的形态。
            (masks, autoReverseSignal) = DecodeSemantic(semanticLogits);
        }
        else if (outputs is [var boxes, var prototypes] && boxes.Rank == 3 && prototypes.Rank == 4)
        {
            masks = DecodeInstance(boxes, prototypes, out autoReverseSignal);
        }
        else
        {
            throw new InvalidOperationException(
                "海岸模型输出格式不受支持：需要语义概率图 [1,C,H,W]、类别图 [1,H,W]，或检测框+原型掩码。");
        }

        var feetX = reference.FeetX / 4;
        var feetY = reference.FeetY / 4;
        if (preview is not null)
            preview.Mask = new(masks, gridWidth, 0, 0, 4, Coastline: true);
        var observation = CoastlineObservation.FromMasks(masks, gridWidth, gridHeight, feetX, feetY);
        return observation with { AutoReverseSignal = autoReverseSignal };

        (int Sea, int Beach, int Dock, int Marker, int Rock, int Count) ResolveRoles()
        {
            var names = ClassNames.Matches(model.Metadata.GetValueOrDefault("names", ""));
            if (names.Count == 0)
                // 语义模型未写元数据时按约定顺序：0=海洋、1=沙滩、2=码头，可选 3=自动换向标记、4=石头。
                return (0, 1, 2, -1, -1, 3);

            var map = names.ToDictionary(match => match.Groups[2].Value, match => int.Parse(match.Groups[1].Value),
                StringComparer.OrdinalIgnoreCase);
            if (!FindRole(map, out var sea, "haiyang", "sea", "海洋") ||
                !FindRole(map, out var beach, "shatan", "beach", "沙滩") ||
                !FindRole(map, out var dock, "matou", "dock", "码头") ||
                !map.Values.Order().SequenceEqual(Enumerable.Range(0, map.Count)))
                throw new InvalidOperationException("海岸模型必须包含连续编号的海洋、沙滩和码头类别。");
            var marker = FindRole(map, out var found,
                "marker", "reverse", "huangxiang", "换向", "标记", "箭头") ? found : -1;
            var rock = FindRole(map, out var foundRock,
                "shitou", "rock", "jiaoshi", "石头", "礁石") ? foundRock : -1;
            return (sea, beach, dock, marker, rock, map.Count);
        }

        (int[] X, int[] Y) CreateSampleCoordinates(int outWidth, int outHeight)
        {
            var sampleX = new int[gridWidth];
            for (var x = 0; x < gridWidth; x++)
            {
                var frameX = clientArea.X + x * (double)clientArea.Width / gridWidth;
                sampleX[x] = Math.Clamp((int)((padX + frameX * scale) * outWidth / width), 0, outWidth - 1);
            }
            var sampleY = new int[gridHeight];
            for (var y = 0; y < gridHeight; y++)
            {
                var frameY = clientArea.Y + y * (double)clientArea.Height / gridHeight;
                sampleY[y] = Math.Clamp((int)((padY + frameY * scale) * outHeight / height), 0, outHeight - 1);
            }
            return (sampleX, sampleY);
        }

        (byte[] Masks, bool Marker) DecodeSemanticLabels(Tensor<float> labels)
        {
            if (labels.Dimensions[0] != 1)
                throw new InvalidOperationException("海岸类别图必须是单张输出 [1,H,W]。");
            var outHeight = labels.Dimensions[1];
            var outWidth = labels.Dimensions[2];
            if (outHeight <= 0 || outWidth <= 0)
                throw new InvalidOperationException("海岸类别图尺寸无效。");

            var (sampleX, sampleY) = CreateSampleCoordinates(outWidth, outHeight);
            var result = new byte[gridWidth * gridHeight];
            var marker = false;
            for (var y = 0; y < gridHeight; y++)
            for (var x = 0; x < gridWidth; x++)
            {
                var value = labels[0, sampleY[y], sampleX[x]];
                if (!float.IsFinite(value))
                    continue;
                var label = (int)MathF.Round(value);
                if (label < 0 || label >= classCount || MathF.Abs(value - label) > .01f)
                    continue;
                if (markerId >= 0 && label == markerId)
                {
                    marker = true;
                    continue;
                }
                result[y * gridWidth + x] = label == seaId ? (byte)1 :
                    label == beachId ? (byte)2 :
                    label == dockId ? (byte)4 :
                    label == rockId ? (byte)8 : (byte)0;
            }
            return (result, marker);
        }

        (byte[] Masks, bool Marker) DecodeSemantic(Tensor<float> logits)
        {
            var channels = logits.Dimensions[1];
            var outHeight = logits.Dimensions[2];
            var outWidth = logits.Dimensions[3];
            if (channels < 3)
                throw new InvalidOperationException("海岸语义模型至少需要海洋、沙滩、码头三个通道。");

            var (sampleX, sampleY) = CreateSampleCoordinates(outWidth, outHeight);

            var useSoftmax = LooksLikeLogits(logits, channels, outHeight, outWidth);
            var threshold = options.MaskThreshold / 100f;
            var result = new byte[gridWidth * gridHeight];
            var marker = false;
            for (var y = 0; y < gridHeight; y++)
            for (var x = 0; x < gridWidth; x++)
            {
                var row = sampleY[y];
                var column = sampleX[x];
                var best = float.NegativeInfinity;
                var label = -1;
                for (var channel = 0; channel < channels; channel++)
                {
                    var value = logits[0, channel, row, column];
                    if (value <= best)
                        continue;
                    best = value;
                    label = channel;
                }
                if (label < 0)
                    continue;

                var confidence = useSoftmax ? SoftmaxConfidence(logits, channels, row, column, best) : best;
                if (confidence < threshold)
                    continue;
                if (markerId >= 0 && label == markerId)
                {
                    // 自动换向标记：只作为信号，不进掩码，否则会把海岸区域啃出空洞。
                    marker = true;
                    continue;
                }
                result[y * gridWidth + x] = label == seaId ? (byte)1 : label == beachId ? (byte)2 : label == dockId ? (byte)4 : label == rockId ? (byte)8 : (byte)0;
            }
            return (result, marker);
        }

        byte[] DecodeInstance(Tensor<float> boxes, Tensor<float> prototypes, out bool marker)
        {
            marker = false;
            var channels = prototypes.Dimensions[1];
            var protoHeight = prototypes.Dimensions[2];
            var protoWidth = prototypes.Dimensions[3];
            var endToEnd = bool.TryParse(model.Metadata.GetValueOrDefault("end2end"), out var isEndToEnd) && isEndToEnd;
            var maskStart = endToEnd ? 6 : 4 + classCount;
            var features = maskStart + channels;
            var transposed = boxes.Dimensions[1] == features;
            if (!transposed && boxes.Dimensions[2] != features)
                throw new InvalidOperationException("海岸模型输出类别与掩码维度不一致。");
            float At(int row, int column) => transposed ? boxes[0, column, row] : boxes[0, row, column];

            var candidates = new List<CoastBox>();
            var count = boxes.Dimensions[transposed ? 2 : 1];
            for (var row = 0; row < count; row++)
            {
                var label = endToEnd ? (int)At(row, 5) : 0;
                var score = At(row, 4);
                if (!endToEnd)
                    for (var candidate = 1; candidate < classCount; candidate++)
                        if (At(row, 4 + candidate) > score)
                        {
                            label = candidate;
                            score = At(row, 4 + candidate);
                        }
                if (!float.IsFinite(score) || score < options.Confidence / 100f)
                    continue;
                var isAutoReverseMarker = options.Direction == CoastlineDirection.Auto && label == 3;
                if (!isAutoReverseMarker && label != seaId && label != beachId && label != dockId && label != rockId)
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
                        marker = true;
                    else
                        candidates.Add(box);
                }
            }

            var result = new byte[gridWidth * gridHeight];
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
                    var role = box.Label == seaId ? 1 : box.Label == beachId ? 2 : box.Label == dockId ? 4 : 8;
                    for (var y = y0; y < y1; y++)
                    for (var x = x0; x < x1; x++)
                        if (values[sampleY[y] * protoWidth + sampleX[x]] >= threshold)
                            result[y * gridWidth + x] |= (byte)role;
                    if (kept.Count == 40)
                        break;
                }
            }
            return result;
        }
    }

    /// <summary>
    /// 采样判断输出是 logits 还是已归一化的概率图。概率必然落在 0~1，越界即视为 logits。
    /// </summary>
    private static bool LooksLikeLogits(Tensor<float> values, int channels, int height, int width)
    {
        var stepX = Math.Max(1, width / 16);
        var stepY = Math.Max(1, height / 16);
        for (var y = 0; y < height; y += stepY)
        for (var x = 0; x < width; x += stepX)
        for (var channel = 0; channel < channels; channel++)
        {
            var value = values[0, channel, y, x];
            if (value > 1.001f || value < -0.001f)
                return true;
        }
        return false;
    }

    /// <summary>按 softmax 计算该像素最大类别的置信度；只做相对比较，数值稳定性由减去 best 保证。</summary>
    private static float SoftmaxConfidence(Tensor<float> values, int channels, int row, int column, float best)
    {
        var sum = 0d;
        for (var channel = 0; channel < channels; channel++)
            sum += Math.Exp(values[0, channel, row, column] - best);
        return (float)(1d / sum);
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
