using System.ComponentModel;
using System.Runtime.InteropServices;

namespace XXB.Desktop.ChildSession;

internal readonly record struct MouseCaptureBounds(int Left, int Top, int Right, int Bottom)
{
    public bool IsValid => Right > Left && Bottom > Top;
}

internal readonly record struct MouseCaptureUpdate(
    bool UnexpectedlyChanged,
    MouseCaptureBounds ExpectedBounds,
    MouseCaptureBounds? PreviousBounds,
    bool GetClipCursorSucceeded,
    int GetClipCursorErrorCode);

internal sealed class MouseCursorCapture : IDisposable
{
    private const int MaxCursorHideAttempts = 64;
    private const int MetricVirtualLeft = 76;
    private const int MetricVirtualTop = 77;
    private const int MetricVirtualWidth = 78;
    private const int MetricVirtualHeight = 79;

    private NativeRect previousClipRect;
    private MouseCaptureBounds appliedBounds;
    private bool hasPreviousClipRect;
    private bool captureSessionActive;
    private bool restrictionApplied;
    private bool disposed;
    private int cursorHideCallCount;

    public MouseCaptureUpdate? Capture(MouseCaptureBounds bounds, bool hideCursor = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!bounds.IsValid)
            throw new ArgumentOutOfRangeException(nameof(bounds), "鼠标捕获区域无效。");

        if (!captureSessionActive)
        {
            hasPreviousClipRect = GetClipCursor(out previousClipRect)
                && !IsVirtualDesktopBounds(previousClipRect);
            captureSessionActive = true;
        }

        var clipRect = NativeRect.FromBounds(bounds);
        var hadSameRestriction = restrictionApplied && appliedBounds == bounds;
        var clipQuerySucceeded = false;
        var clipQueryErrorCode = 0;
        var currentClipRect = default(NativeRect);
        MouseCaptureBounds? previousBounds = null;
        if (hadSameRestriction)
        {
            clipQuerySucceeded = GetClipCursor(out currentClipRect);
            clipQueryErrorCode = clipQuerySucceeded ? 0 : Marshal.GetLastWin32Error();
            if (clipQuerySucceeded)
            {
                previousBounds = new MouseCaptureBounds(
                    currentClipRect.Left,
                    currentClipRect.Top,
                    currentClipRect.Right,
                    currentClipRect.Bottom);
            }
        }

        if (restrictionApplied
            && appliedBounds == bounds
            && clipQuerySucceeded
            && currentClipRect.HasSameBounds(clipRect))
        {
            SetCursorVisibility(hideCursor);
            return null;
        }

        if (!ClipCursor(ref clipRect))
        {
            var errorCode = Marshal.GetLastWin32Error();
            if (!clipQuerySucceeded && GetClipCursor(out currentClipRect))
            {
                previousBounds = new MouseCaptureBounds(
                    currentClipRect.Left,
                    currentClipRect.Top,
                    currentClipRect.Right,
                    currentClipRect.Bottom);
            }
            else if (!clipQuerySucceeded)
            {
                clipQueryErrorCode = Marshal.GetLastWin32Error();
            }
            var actualBounds = previousBounds is { } actual
                ? $"[{actual.Left},{actual.Top},{actual.Right},{actual.Bottom}]"
                : $"读取失败（Win32={clipQueryErrorCode}）";
            var error = new Win32Exception(
                errorCode,
                $"限制鼠标到桌面分身画面失败；目标区域=[{bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}]；"
                + $"调用前实际区域={actualBounds}；ClipCursor Win32={errorCode}。");
            if (!restrictionApplied)
                Release();
            throw error;
        }

        appliedBounds = bounds;
        SetCursorVisibility(hideCursor);
        restrictionApplied = true;
        return new MouseCaptureUpdate(
            hadSameRestriction && (!clipQuerySucceeded || previousBounds != bounds),
            bounds,
            previousBounds,
            clipQuerySucceeded,
            clipQueryErrorCode);
    }

    private void SetCursorVisibility(bool hideCursor)
    {
        if (hideCursor && cursorHideCallCount == 0)
            HideCursor();
        else if (!hideCursor && cursorHideCallCount > 0)
            RestoreCursorVisibility();
    }

    public void ReleaseTemporarily()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!captureSessionActive || !restrictionApplied)
            return;

        RestorePreviousClip();
        RestoreCursorVisibility();
        restrictionApplied = false;
        appliedBounds = default;
    }

    public void Release()
    {
        if (!captureSessionActive)
            return;

        RestorePreviousClip();
        RestoreCursorVisibility();
        hasPreviousClipRect = false;
        captureSessionActive = false;
        restrictionApplied = false;
        appliedBounds = default;
    }

    private void RestorePreviousClip()
    {
        if (hasPreviousClipRect)
            _ = ClipCursor(ref previousClipRect);
        else
            _ = ReleaseClipCursor(nint.Zero);
    }

    private void HideCursor()
    {
        var displayCount = 0;
        do
        {
            displayCount = ShowCursor(false);
            cursorHideCallCount++;
        }
        while (displayCount >= 0 && cursorHideCallCount < MaxCursorHideAttempts);

        if (displayCount >= 0)
        {
            RestoreCursorVisibility();
            throw new InvalidOperationException("Windows 未能隐藏本地鼠标指针。");
        }
    }

    private void RestoreCursorVisibility()
    {
        while (cursorHideCallCount > 0)
        {
            _ = ShowCursor(true);
            cursorHideCallCount--;
        }
    }

    private static bool IsVirtualDesktopBounds(NativeRect rect)
    {
        var left = GetSystemMetrics(MetricVirtualLeft);
        var top = GetSystemMetrics(MetricVirtualTop);
        var width = GetSystemMetrics(MetricVirtualWidth);
        var height = GetSystemMetrics(MetricVirtualHeight);
        return rect.Left == left
               && rect.Top == top
               && rect.Right == left + width
               && rect.Bottom == top + height;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        Release();
        disposed = true;
        GC.SuppressFinalize(this);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public static NativeRect FromBounds(MouseCaptureBounds bounds) => new()
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Right = bounds.Right,
            Bottom = bounds.Bottom
        };

        public readonly bool HasSameBounds(NativeRect other) =>
            Left == other.Left
            && Top == other.Top
            && Right == other.Right
            && Bottom == other.Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClipCursor(out NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(ref NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseClipCursor(nint rect);

    [DllImport("user32.dll")]
    private static extern int ShowCursor([MarshalAs(UnmanagedType.Bool)] bool show);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
