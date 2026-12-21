using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace ImageCatalog.Wpf.WindowsTests;

/// <summary>Injects key and mouse press/release pairs into the foreground WPF test window only.</summary>
internal static class NativeInput
{
    /// <summary>Injects a full key press via the native Windows input queue.</summary>
    public static void Press(Window window, FrameworkElement target, Key key)
    {
        CheckForeground(window);
        if (!target.IsKeyboardFocused) throw new InvalidOperationException("The intended test control does not have focus.");
        ushort code = (ushort)KeyInterop.VirtualKeyFromKey(key);
        uint flags = key is Key.Up or Key.Down ? 1u : 0u;
        Send([new() { Type = 1, Data = new() { Key = new() { VirtualKey = code, Flags = flags } } },
              new() { Type = 1, Data = new() { Key = new() { VirtualKey = code, Flags = flags | 2 } } }]);
    }

    /// <summary>Injects one balanced Shift+F10 chord in a single batch into the focused workspace.</summary>
    internal static void ShiftF10(Window window, FrameworkElement target)
    {
        CheckForeground(window);
        if (!target.IsKeyboardFocused) throw new InvalidOperationException("The selected directory item lost focus.");
        ushort shift = (ushort)KeyInterop.VirtualKeyFromKey(Key.LeftShift);
        ushort f10 = (ushort)KeyInterop.VirtualKeyFromKey(Key.F10);
        Send([new() { Type = 1, Data = new() { Key = new() { VirtualKey = shift } } },
              new() { Type = 1, Data = new() { Key = new() { VirtualKey = f10 } } },
              new() { Type = 1, Data = new() { Key = new() { VirtualKey = f10, Flags = 2 } } },
              new() { Type = 1, Data = new() { Key = new() { VirtualKey = shift, Flags = 2 } } }]);
    }

    /// <summary>Clicks the middle of a visible item in the test window or its popup.</summary>
    public static void Click(Window window, FrameworkElement target)
    {
        Move(window, target);
        Send([new() { Data = new() { Mouse = new() { Flags = 2 } } },
              new() { Data = new() { Mouse = new() { Flags = 4 } } }]);
    }

    /// <summary>Right-clicks only after checking focus, presentation source and occlusion.</summary>
    internal static void RightClick(Window window, FrameworkElement target)
    {
        Move(window, target);
        Send([new() { Data = new() { Mouse = new() { Flags = 8 } } },
              new() { Data = new() { Mouse = new() { Flags = 16 } } }]);
    }

    /// <summary>Moves the pointer over a visible test control without clicking.</summary>
    public static void Move(Window window, FrameworkElement target)
    {
        CheckForeground(window);
        if (!target.IsVisible || target.ActualWidth <= 0 || target.ActualHeight <= 0)
            throw new InvalidOperationException("The intended test item is not visible.");
        var point = target.PointToScreen(new(target.ActualWidth / 2, target.ActualHeight / 2));
        var coordinate = new ScreenPoint { X = (int)point.X, Y = (int)point.Y };
        var hit = WindowFromPoint(coordinate);
        if (PresentationSource.FromVisual(target) is not HwndSource source ||
            (hit != source.Handle && !IsChild(source.Handle, hit)))
            throw new InvalidOperationException("The intended test item is obscured by another window.");
        if (!SetCursorPos(coordinate.X, coordinate.Y)) throw new Win32Exception();
    }

    /// <summary>Prevents native input from reaching another foreground window.</summary>
    private static void CheckForeground(Window window)
    {
        if (GetForegroundWindow() != new WindowInteropHelper(window).Handle)
            throw new InvalidOperationException("The test window must be foreground on an interactive Windows desktop.");
    }

    /// <summary>Submits all input records or fails if Windows blocks injection.</summary>
    private static void Send(Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Describes the Win32 INPUT record.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }

    /// <summary>Provides the native keyboard/mouse union layout and alignment.</summary>
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Key;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    /// <summary>Describes a Win32 KEYBDINPUT record.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    /// <summary>Describes a Win32 MOUSEINPUT record.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    /// <summary>Describes a Win32 POINT for mouse hit testing.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X; public int Y; }

    /// <summary>Returns the window occupying the target cursor coordinate.</summary>
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(ScreenPoint point);

    /// <summary>Determines whether an input hit belongs to the target window.</summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    /// <summary>Queues keyboard or mouse records in Windows.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    /// <summary>Returns the active foreground window handle.</summary>
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>Moves the test cursor to a screen coordinate.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
}
