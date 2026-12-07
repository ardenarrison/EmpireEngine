using System.Runtime.InteropServices;
using Engine.Core.Scripting;

namespace Engine.Brutal.Gfx;

// Reads Nintendo Joy-Cons on macOS straight from the system's HID layer. macOS puts a connected Joy-Con into its full data mode
// (report 0x30: every button and both analog sticks), but GLFW only reads the simple mode, so through GLFW a Joy-Con shows nothing.
// A left and a right Joy-Con together are one controller laid out like a Pro Controller; one alone is a controller held sideways.
public static unsafe class JoyConHid
{
    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int NintendoVendor = 0x057E, JoyConLeft = 0x2006, JoyConRight = 0x2007;
    private const double FreshSeconds = 1.0;   // a Joy-Con that has sent nothing for this long is gone (full mode sends about 60 a second)
    private const float StickRange = 1100f;    // how far a stick moves from rest, in its 12-bit units

    [DllImport(IOKit)] private static extern IntPtr IOHIDManagerCreate(IntPtr allocator, uint options);
    [DllImport(IOKit)] private static extern void IOHIDManagerSetDeviceMatching(IntPtr manager, IntPtr matching);
    [DllImport(IOKit)] private static extern void IOHIDManagerRegisterInputReportCallback(IntPtr manager, IntPtr callback, IntPtr context);
    [DllImport(IOKit)] private static extern void IOHIDManagerScheduleWithRunLoop(IntPtr manager, IntPtr runLoop, IntPtr mode);
    [DllImport(IOKit)] private static extern int IOHIDManagerOpen(IntPtr manager, uint options);
    [DllImport(IOKit)] private static extern IntPtr IOHIDDeviceGetProperty(IntPtr device, IntPtr key);

    [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryCreateMutable(IntPtr allocator, nint capacity, IntPtr keyCallbacks, IntPtr valueCallbacks);
    [DllImport(CoreFoundation)] private static extern void CFDictionarySetValue(IntPtr dictionary, IntPtr key, IntPtr value);
    [DllImport(CoreFoundation)] private static extern IntPtr CFNumberCreate(IntPtr allocator, int type, int* value);
    [DllImport(CoreFoundation)] private static extern byte CFNumberGetValue(IntPtr number, int type, int* value);
    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);
    [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetCurrent();
    [DllImport(CoreFoundation)] private static extern int CFRunLoopRunInMode(IntPtr mode, double seconds, byte returnAfterSourceHandled);

    private sealed class Device
    {
        public bool IsLeft;
        public byte[] Report = new byte[12];
        public long Seen;                       // Environment.TickCount64 of the last report
        public bool HasCenter;
        public float CenterX, CenterY;          // where the stick rested in the first report
    }

    private static readonly Dictionary<IntPtr, Device> Devices = [];
    private static readonly object Gate = new();
    private static bool _started;
    private static IntPtr _keyProduct;

    // Starts listening on a background thread. Safe to call more than once; does nothing away from macOS.
    public static void Start()
    {
        if (_started || !OperatingSystem.IsMacOS()) return;
        _started = true;
        var thread = new Thread(Listen) { IsBackground = true, Name = "Joy-Con HID" };
        thread.Start();
    }

    private static void Listen()
    {
        try
        {
            var core = NativeLibrary.Load(CoreFoundation);
            IntPtr mode = Marshal.ReadIntPtr(NativeLibrary.GetExport(core, "kCFRunLoopDefaultMode"));
            IntPtr keyCallbacks = NativeLibrary.GetExport(core, "kCFTypeDictionaryKeyCallBacks");
            IntPtr valueCallbacks = NativeLibrary.GetExport(core, "kCFTypeDictionaryValueCallBacks");

            const uint Utf8 = 0x08000100;
            _keyProduct = CFStringCreateWithCString(IntPtr.Zero, "ProductID", Utf8);
            IntPtr matching = CFDictionaryCreateMutable(IntPtr.Zero, 0, keyCallbacks, valueCallbacks);
            int vendor = NintendoVendor;
            CFDictionarySetValue(matching, CFStringCreateWithCString(IntPtr.Zero, "VendorID", Utf8), CFNumberCreate(IntPtr.Zero, 9, &vendor));

            IntPtr manager = IOHIDManagerCreate(IntPtr.Zero, 0);
            IOHIDManagerSetDeviceMatching(manager, matching);
            IOHIDManagerRegisterInputReportCallback(manager, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, int, uint, byte*, nint, void>)&OnReport, IntPtr.Zero);
            IOHIDManagerScheduleWithRunLoop(manager, CFRunLoopGetCurrent(), mode);
            if (IOHIDManagerOpen(manager, 0) != 0) return;

            while (true) CFRunLoopRunInMode(mode, 1.0, 0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Joy-Cons can't be read: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnReport(IntPtr context, int result, IntPtr sender, int type, uint reportId, byte* report, nint length)
    {
        try
        {
            // Full-mode reports (0x30 and the 0x21 replies, 0x31 to 0x33) carry the buttons from byte 3 and the sticks from byte 6.
            if (length < 12 || report[0] is not (0x30 or 0x21 or 0x31 or 0x32 or 0x33)) return;
            lock (Gate)
            {
                if (!Devices.TryGetValue(sender, out var device))
                {
                    int product = 0;
                    IntPtr number = IOHIDDeviceGetProperty(sender, _keyProduct);
                    if (number == IntPtr.Zero || CFNumberGetValue(number, 3, &product) == 0) return;
                    if (product is not (JoyConLeft or JoyConRight)) return;
                    Devices[sender] = device = new Device { IsLeft = product == JoyConLeft };
                }
                for (int i = 0; i < 12; i++) device.Report[i] = report[i];
                device.Seen = Environment.TickCount64;
                if (!device.HasCenter)
                {
                    var (x, y) = RawStick(device);
                    (device.CenterX, device.CenterY, device.HasCenter) = (x, y, true);
                }
            }
        }
        catch
        {
            // a callback from native code must never throw
        }
    }

    // The device's stick as two 12-bit numbers.
    private static (float X, float Y) RawStick(Device d)
    {
        int at = d.IsLeft ? 6 : 9;
        int x = d.Report[at] | ((d.Report[at + 1] & 0x0F) << 8);
        int y = (d.Report[at + 1] >> 4) | (d.Report[at + 2] << 4);
        return (x, y);
    }

    // The stick from -1 to 1 with right and up positive, measured from where it rested when the Joy-Con connected.
    private static (float X, float Y) Stick(Device d)
    {
        var (x, y) = RawStick(d);
        return (Math.Clamp((x - d.CenterX) / StickRange, -1f, 1f), Math.Clamp((y - d.CenterY) / StickRange, -1f, 1f));
    }

    // The controllers made from the Joy-Cons connected now: one for a pair, or one each for a Joy-Con on its own.
    public static List<GamepadState> Read(int buttonCount, int axisCount)
    {
        var result = new List<GamepadState>();
        Device? left = null, right = null;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            foreach (var d in Devices.Values)
            {
                if (now - d.Seen > FreshSeconds * 1000) continue;
                if (d.IsLeft) left ??= Snapshot(d);
                else right ??= Snapshot(d);
            }
        }

        if (left is not null && right is not null) result.Add(Pair(left, right, buttonCount, axisCount));
        else if (left is not null) result.Add(Sideways(left, buttonCount, axisCount));
        else if (right is not null) result.Add(Sideways(right, buttonCount, axisCount));
        return result;
    }

    private static Device Snapshot(Device d) => new()
    {
        IsLeft = d.IsLeft, Report = (byte[])d.Report.Clone(), Seen = d.Seen, HasCenter = d.HasCenter, CenterX = d.CenterX, CenterY = d.CenterY,
    };

    // Left on the left half's report, right on the right half's: A/B/X/Y and R/ZR from the right byte 3, the pad and L/ZL from the
    // left byte 5, and Minus, Plus, Home and the stick clicks from byte 4.
    private static GamepadState Pair(Device l, Device r, int buttonCount, int axisCount)
    {
        var buttons = new bool[buttonCount];
        var axes = new float[axisCount];
        bool Right(int bit) => (r.Report[3] & bit) != 0;
        bool Left(int bit) => (l.Report[5] & bit) != 0;

        buttons[(int)GamepadButton.South] = Right(0x04);
        buttons[(int)GamepadButton.East] = Right(0x08);
        buttons[(int)GamepadButton.West] = Right(0x01);
        buttons[(int)GamepadButton.North] = Right(0x02);
        buttons[(int)GamepadButton.RightBumper] = Right(0x40);
        buttons[(int)GamepadButton.LeftBumper] = Left(0x40);
        buttons[(int)GamepadButton.DpadDown] = Left(0x01);
        buttons[(int)GamepadButton.DpadUp] = Left(0x02);
        buttons[(int)GamepadButton.DpadRight] = Left(0x04);
        buttons[(int)GamepadButton.DpadLeft] = Left(0x08);
        buttons[(int)GamepadButton.Back] = (l.Report[4] & 0x01) != 0;
        buttons[(int)GamepadButton.Start] = (r.Report[4] & 0x02) != 0;
        buttons[(int)GamepadButton.LeftStick] = (l.Report[4] & 0x08) != 0;
        buttons[(int)GamepadButton.RightStick] = (r.Report[4] & 0x04) != 0;
        buttons[(int)GamepadButton.Guide] = (r.Report[4] & 0x10) != 0;

        (axes[(int)GamepadAxis.LeftX], axes[(int)GamepadAxis.LeftY]) = Stick(l);
        (axes[(int)GamepadAxis.RightX], axes[(int)GamepadAxis.RightY]) = Stick(r);
        axes[(int)GamepadAxis.LeftTrigger] = Left(0x80) ? 1f : 0f;
        axes[(int)GamepadAxis.RightTrigger] = Right(0x80) ? 1f : 0f;
        return new GamepadState("Joy-Con (L+R)", buttons, axes);
    }

    // One Joy-Con held sideways with its rail (SL and SR) on top: its stick is the left stick, its four buttons are the face buttons
    // as they now sit, and SL and SR are the bumpers.
    private static GamepadState Sideways(Device d, int buttonCount, int axisCount)
    {
        var buttons = new bool[buttonCount];
        var axes = new float[axisCount];
        var (x, y) = Stick(d);
        if (d.IsLeft)
        {
            // turned clockwise: its top button points right, its right one down, its bottom one left and its left one up
            bool Bit(int bit) => (d.Report[5] & bit) != 0;
            buttons[(int)GamepadButton.East] = Bit(0x02);
            buttons[(int)GamepadButton.South] = Bit(0x04);
            buttons[(int)GamepadButton.West] = Bit(0x01);
            buttons[(int)GamepadButton.North] = Bit(0x08);
            buttons[(int)GamepadButton.LeftBumper] = Bit(0x20);
            buttons[(int)GamepadButton.RightBumper] = Bit(0x10);
            buttons[(int)GamepadButton.Back] = (d.Report[4] & 0x01) != 0;
            buttons[(int)GamepadButton.LeftStick] = (d.Report[4] & 0x08) != 0;
            (axes[(int)GamepadAxis.LeftX], axes[(int)GamepadAxis.LeftY]) = (y, -x);
            return new GamepadState("Joy-Con (L)", buttons, axes);
        }
        else
        {
            // turned counter-clockwise: its bottom button (B) points right, left (Y) down, top (X) left and right (A) up
            bool Bit(int bit) => (d.Report[3] & bit) != 0;
            buttons[(int)GamepadButton.East] = Bit(0x04);
            buttons[(int)GamepadButton.South] = Bit(0x01);
            buttons[(int)GamepadButton.West] = Bit(0x02);
            buttons[(int)GamepadButton.North] = Bit(0x08);
            buttons[(int)GamepadButton.LeftBumper] = Bit(0x20);
            buttons[(int)GamepadButton.RightBumper] = Bit(0x10);
            buttons[(int)GamepadButton.Start] = (d.Report[4] & 0x02) != 0;
            buttons[(int)GamepadButton.LeftStick] = (d.Report[4] & 0x04) != 0;
            (axes[(int)GamepadAxis.LeftX], axes[(int)GamepadAxis.LeftY]) = (-y, x);
            return new GamepadState("Joy-Con (R)", buttons, axes);
        }
    }
}
