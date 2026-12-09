using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;

namespace XXB.Desktop.ChildSession;

internal sealed class RawInputMouseMonitor : IDisposable
{
    private const int WindowMessageInput = 0x00FF;
    private const uint RawInputMouse = 0;
    private const uint RawInputCommand = 0x10000003;
    private const ushort GenericDesktopUsagePage = 0x01;
    private const ushort MouseUsage = 0x02;
    private const uint InputSink = 0x00000100;
    private const uint Remove = 0x00000001;
    private const ushort MouseMoveAbsolute = 0x0001;
    private static readonly nint MessageOnlyWindow = new(-3);

    private readonly Action<int, int> onMovement;
    private readonly ManualResetEventSlim initialized = new();
    private Thread? messageThread;
    private Dispatcher? dispatcher;
    private HwndSource? source;
    private Exception? initializationError;
    private bool registered;
    private int stopRequested;
    private int disposed;

    public RawInputMouseMonitor(Action<int, int> onMovement)
    {
        this.onMovement = onMovement;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (messageThread is not null)
            throw new InvalidOperationException("Raw Input 鼠标监听器已经启动。");

        messageThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "XXB Desktop Twin Raw Mouse"
        };
        messageThread.SetApartmentState(ApartmentState.STA);
        messageThread.Start();

        if (!initialized.Wait(TimeSpan.FromSeconds(10)))
        {
            RequestStop();
            throw new TimeoutException("Raw Input 鼠标监听线程初始化超时。");
        }

        if (initializationError is { } error)
            throw new InvalidOperationException("无法启动 Raw Input 鼠标监听器。", error);
    }

    private void RunMessageLoop()
    {
        try
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            source = new HwndSource(new HwndSourceParameters("XXB Desktop Twin Raw Mouse")
            {
                ParentWindow = MessageOnlyWindow,
                WindowStyle = 0
            });
            source.AddHook(WindowProc);
            RegisterMouseInput(source.Handle);
            registered = true;
            initialized.Set();

            if (Volatile.Read(ref stopRequested) != 0)
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);

            Dispatcher.Run();
        }
        catch (Exception error)
        {
            initializationError ??= error;
            initialized.Set();
        }
        finally
        {
            Cleanup();
            initialized.Set();
        }
    }

    private nint WindowProc(
        nint hwnd,
        int message,
        nint wParam,
        nint lParam,
        ref bool handled)
    {
        if (message != WindowMessageInput)
            return nint.Zero;

        try
        {
            ReadMouseMovement(lParam);
        }
        catch
        {
            // A malformed or transient WM_INPUT report must not terminate capture.
        }

        handled = false;
        return nint.Zero;
    }

    private void ReadMouseMovement(nint rawInputHandle)
    {
        var headerSize = checked((uint)Marshal.SizeOf<RawInputHeader>());
        uint size = 0;
        var result = GetRawInputData(
            rawInputHandle,
            RawInputCommand,
            nint.Zero,
            ref size,
            headerSize);
        if (result == uint.MaxValue)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var minimumSize = checked(headerSize + checked((uint)Marshal.SizeOf<RawMouseData>()));
        if (size < minimumSize)
            return;

        var buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            var readSize = size;
            result = GetRawInputData(
                rawInputHandle,
                RawInputCommand,
                buffer,
                ref readSize,
                headerSize);
            if (result == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (result < minimumSize || readSize < minimumSize)
                return;

            var input = Marshal.PtrToStructure<RawInputData>(buffer);
            if (input.Header.Type != RawInputMouse
                || (input.Mouse.Flags & MouseMoveAbsolute) != 0
                || input.Mouse.LastX == 0 && input.Mouse.LastY == 0)
            {
                return;
            }

            onMovement(input.Mouse.LastX, input.Mouse.LastY);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void RegisterMouseInput(nint target)
    {
        var devices = new[]
        {
            new RawInputDevice
            {
                UsagePage = GenericDesktopUsagePage,
                Usage = MouseUsage,
                Flags = InputSink,
                Target = target
            }
        };

        if (!RegisterRawInputDevices(
                devices,
                checked((uint)devices.Length),
                checked((uint)Marshal.SizeOf<RawInputDevice>())))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "注册 Raw Input 鼠标设备失败。");
        }
    }

    private void Cleanup()
    {
        if (registered)
        {
            var devices = new[]
            {
                new RawInputDevice
                {
                    UsagePage = GenericDesktopUsagePage,
                    Usage = MouseUsage,
                    Flags = Remove,
                    Target = nint.Zero
                }
            };
            _ = RegisterRawInputDevices(
                devices,
                checked((uint)devices.Length),
                checked((uint)Marshal.SizeOf<RawInputDevice>()));
            registered = false;
        }

        if (source is not null)
        {
            source.RemoveHook(WindowProc);
            source.Dispose();
            source = null;
        }
    }

    private void RequestStop()
    {
        Interlocked.Exchange(ref stopRequested, 1);
        try
        {
            dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        Interlocked.Exchange(ref stopRequested, 1);
        var currentDispatcher = dispatcher;
        if (currentDispatcher is not null)
        {
            try
            {
                if (Thread.CurrentThread == messageThread)
                {
                    Cleanup();
                    currentDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                }
                else
                {
                    currentDispatcher.Invoke(() =>
                    {
                        Cleanup();
                        currentDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                    }, DispatcherPriority.Send);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
            {
            }
        }
        else
        {
            RequestStop();
        }

        var threadStopped = messageThread?.Join(TimeSpan.FromSeconds(2)) ?? true;
        if (threadStopped)
            initialized.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public nint Device;
        public nint WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouseData
    {
        public ushort Flags;
        public uint Buttons;
        public uint RawButtons;
        public int LastX;
        public int LastY;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputData
    {
        public RawInputHeader Header;
        public RawMouseData Mouse;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(
        [In] RawInputDevice[] devices,
        uint deviceCount,
        uint deviceSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        nint rawInput,
        uint command,
        nint data,
        ref uint size,
        uint headerSize);
}
