using System.IO;
using System.Text.Json;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Windows.Storage;

public sealed record LegacyFishingTemplate(string Name, JsonElement Values)
{
    public static IReadOnlyList<LegacyFishingTemplate> Read(JsonElement document)
    {
        var templates = document.GetProperty("templates").EnumerateArray().Select(item =>
        {
            var name = item.GetProperty("name").GetString();
            var values = item.GetProperty("params");
            if (string.IsNullOrWhiteSpace(name) || values.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("旧版钓鱼模板格式无效。");
            return new LegacyFishingTemplate(name, values.Clone());
        }).ToArray();
        return templates;
    }

    public FishingOptions Apply(FishingOptions previous)
    {
        var leftStart = Int("view_x1_min", previous.LeftStart, 0, 99);
        var leftEnd = Int("view_x1_max", previous.LeftEnd, leftStart, 99);
        var rightStart = Int("view_x2_min", previous.RightStart, leftEnd, 100);
        var feet = ReadWhiteLine(previous.WhiteLine);
        return previous with
        {
            LeftStart = leftStart,
            LeftEnd = leftEnd,
            RightStart = rightStart,
            RightEnd = Int("view_x2_max", previous.RightEnd, rightStart, 100),
            FloatTimeout = Seconds("sl:按住保护", previous.FloatTimeout, 0.05, 15),
            RangeDwell = Seconds("sl:短按后等待", Seconds("sl:到位停留", previous.RangeDwell, 0, 15), 0, 15),
            BiteTimeout = Number("sl:咬钩超时", previous.BiteTimeout, 1, 300),
            MouseScaleX = Number("sl:鼠标缩放系数 X", previous.MouseScaleX, 0.1, 20),
            MouseScaleY = Number("sl:鼠标缩放系数 Y", previous.MouseScaleY, 0.1, 20),
            ForwardMilliseconds = Int("sl:短按 W 时长", previous.ForwardMilliseconds, 20, 1000),
            FloatThreshold = Int("conf_float", previous.FloatThreshold, 5, 95),
            AlternateFloatThreshold = Int("conf_float2", previous.AlternateFloatThreshold, 5, 95),
            LineTurn = Int("patrol_turn", previous.LineTurn, 1, 500),
            Find = ReadFind(previous.Find, feet),
            CastMotion = ReadCastMotion(previous.CastMotion ?? new()),
            StaminaVision = ReadStamina(previous.StaminaVision ?? new()),
            WhiteLine = feet,
            PatrolMethod = Values.TryGetProperty("patrol_method", out var method) && method.ValueKind == JsonValueKind.String
                ? method.GetString() == "coastline" ? PatrolMethod.Coastline : PatrolMethod.WhiteLine : previous.PatrolMethod,
            Coastline = ReadCoastline(previous.Coastline),
            ReelVision = ReadReelVision(previous.ReelVision),
            AutoPatrol = Boolean("sw_autopatrol", previous.AutoPatrol),
            Cast = Boolean("sw_cast", previous.Cast),
            Reel = Boolean("sw_reel", previous.Reel),
            Stamina = Boolean("sw_stamina", previous.Stamina)
        };
    }

    private FindFishOptions ReadFind(FindFishOptions previous, WhiteLineOptions feet)
    {
        var updated = previous with
        {
            WaitSeconds = Int("fish_wait", previous.WaitSeconds, 0, 30),
            OverlapThreshold = Int("det_iou", previous.OverlapThreshold, 10, 90),
            TurnSpeed = Int("sl:找鱼转视角速度", previous.TurnSpeed, 500, 5000)
        };

        var patrol = previous.PatrolRegion;
        var general = previous.GeneralRegion;
        var leftOffset = OptionalInt("roi_left", 100, 1200);
        var upOffset = OptionalInt("roi_up", 100, 900);
        var rightOffset = OptionalInt("roi_right", -1200, 1200);
        var downOffset = OptionalInt("roi_down", -900, 900);
        var ignoreTop = OptionalInt("det_ignore_top", 0, 30);
        if (leftOffset is null && upOffset is null && rightOffset is null && downOffset is null && ignoreTop is null)
            return updated;

        if (ignoreTop is { } percent)
            general = FishingRegionMigration.General(percent);
        var left = (feet.FeetX - leftOffset) ?? patrol.X;
        var top = (feet.FeetY - upOffset) ?? patrol.Y;
        var right = (feet.FeetX + rightOffset) ?? patrol.Right;
        var bottom = (feet.FeetY + downOffset) ?? patrol.Bottom;
        return updated with
        {
            PatrolRegion = WindowRegion.FromEdges(left, Math.Max(top, general.Y), right, bottom),
            GeneralRegion = general
        };
    }

    private CastMotionOptions ReadCastMotion(CastMotionOptions previous) =>
        previous with
        {
            DragSpeed = Int("sl:拖漂移动速度", previous.DragSpeed, 500, 5000),
            Arrival = Int("sl:拖动到位阈值", previous.Arrival, 10, 200),
            HoldMilliseconds = Int("sl:到位停留", previous.HoldMilliseconds, 0, 1500),
            ClosedLoop = Boolean("sw_dragloop", previous.ClosedLoop)
        };

    private StaminaVisionOptions ReadStamina(StaminaVisionOptions previous)
    {
        var left = Int("sl:ROI 起 x", previous.Region.X, 0, 1919);
        var top = Int("sl:ROI 起 y", previous.Region.Y, 0, 1079);
        return previous with
        {
            Region = WindowRegion.FromEdges(left, top, Int("sl:ROI 止 x", previous.Region.Right, left + 1, 1920),
                Int("sl:ROI 止 y", previous.Region.Bottom, top + 1, 1080))
        };
    }

    private ReelVisionOptions ReadReelVision(ReelVisionOptions previous)
    {
        var biteLeft = Int("bite_roi_lx", previous.BiteRegion.X, 0, 1919);
        var biteTop = Int("bite_roi_ly", previous.BiteRegion.Y, 0, 1079);
        var lineLeft = Int("reel_roi_lx", previous.TensionRegion.X, 0, 1919);
        var lineTop = Int("reel_roi_ly", previous.TensionRegion.Y, 0, 1079);
        var segments = Int("sl:张力分段数", previous.LineSegments, 2, 30);
        return previous with
        {
            BiteRegion = WindowRegion.FromEdges(biteLeft, biteTop, Int("bite_roi_rx", previous.BiteRegion.Right, biteLeft + 1, 1920),
                Int("bite_roi_ry", previous.BiteRegion.Bottom, biteTop + 1, 1080)),
            TensionRegion = WindowRegion.FromEdges(lineLeft, lineTop, Int("reel_roi_rx", previous.TensionRegion.Right, lineLeft + 1, 1920),
                Int("reel_roi_ry", previous.TensionRegion.Bottom, lineTop + 1, 1080)),
            BiteThreshold = Int("sl:咬钩模板阈值", previous.BiteThreshold, 1, 99),
            LineSegments = segments,
            LooseSegments = Int("sl:松线段数阈值", previous.LooseSegments, 1, segments - 1),
            SegmentPixels = Int("reel_min_px", previous.SegmentPixels, 1, 500)
        };
    }

    private CoastlineOptions ReadCoastline(CoastlineOptions previous) => previous with
    {
        Model = ModelName("coastline_model_path", previous.Model),
        Confidence = Int("coast_confidence", previous.Confidence, 5, 95),
        MaskThreshold = Int("coast_mask_threshold", previous.MaskThreshold, 5, 95),
        TargetX = Int("coast_target_x", previous.TargetX, 20, 80),
        ShoreGap = Int("coast_shore_gap", previous.ShoreGap, 40, 350),
        DockBack = Number("dock_s_sec", previous.DockBack, 0, 15),
        DockRight = Number("dock_d_sec", previous.DockRight, 0, 15),
        DockForward = Number("dock_w_sec", previous.DockForward, 0, 15),
        DockCooldown = Number("dock_cool_sec", previous.DockCooldown, 0, 15),
        TurnSpeed = Int("coast_turn_speed", previous.TurnSpeed, 200, 8000),
        MinimumTurnSpeed = Int("coast_turn_speed_min", previous.MinimumTurnSpeed, 200, 8000)
    };

    private WhiteLineOptions ReadWhiteLine(WhiteLineOptions previous)
    {
        var inner = Int("ring_r1", previous.InnerRadius, 10, 300);
        var resumeFrom = Int("resume_ang_lo", previous.ResumeFrom, 0, 270);
        // 旧模板的 arc_end 固定以 180°（正左）收尾，起点 = 180 - Arc；换算成新参数 ArcStart。
        var arc = Int("arc_end", previous.Arc, 90, 270);
        return previous with
        {
            FeetX = Int("sl:人物坐标 X", previous.FeetX, 0, 1919),
            FeetY = Int("sl:人物坐标 Y", previous.FeetY, 0, 1079),
            InnerRadius = inner,
            OuterRadius = Int("ring_r2", previous.OuterRadius, Math.Max(inner, 80), 800),
            RadiusGrowth = Int("ring_grow", previous.RadiusGrowth, 0, 600),
            FeetGap = Int("feet_gap", previous.FeetGap, 0, 120),
            Arc = arc,
            ArcStart = ((180 - arc) % 360 + 360) % 360,
            MinimumPoints = Int("ring_min", previous.MinimumPoints, 5, 150),
            MaximumHalfWidth = Int("line_block_half", previous.MaximumHalfWidth, 0, 300),
            TopComponents = Int("white_topk", previous.TopComponents, 0, 20),
            MinimumRadialSpan = Int("white_min_radial_span", previous.MinimumRadialSpan, 0, 400),
            ResumeFrom = resumeFrom,
            ResumeTo = Int("resume_ang_hi", previous.ResumeTo, resumeFrom, 270)
        };
    }

    public int Int(string key, int fallback, int minimum, int maximum) => (int)Number(key, fallback, minimum, maximum);

    private int? OptionalInt(string key, int minimum, int maximum) => (int?)ReadNumber(key, minimum, maximum);

    private double Number(string key, double fallback, double minimum, double maximum) =>
        ReadNumber(key, minimum, maximum) ?? Math.Clamp(fallback, minimum, maximum);

    private double? ReadNumber(string key, double minimum, double maximum) =>
        Values.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) ? Math.Clamp(number, minimum, maximum) : null;

    private double Seconds(string key, double fallback, double minimum, double maximum) =>
        Number(key, fallback * 1000, minimum * 1000, maximum * 1000) / 1000;

    public bool Boolean(string key, bool fallback) => Values.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;

    public string ModelName(string key, string fallback) =>
        Values.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } model ? Path.GetFileName(model) : fallback;
}
