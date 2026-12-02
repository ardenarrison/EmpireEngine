using System.Runtime.InteropServices;

namespace Editor;

// Which modifier keys (Shift, Control, Option, Command) are really down, asked of macOS itself.
//
// The editor learns of modifier keys from the window's key events. A macOS shortcut can swallow the release (a screenshot with
// Command + Shift + 4, the app switcher, Spotlight), and then the editor believes Command is still held. Every text box treats
// Command as "select all, then replace": typing does nothing and Delete clears the whole text, until Command is pressed and
// released again. The editor's modifier checks also ask macOS, once a frame, and count a key as down only when it agrees.
public static class MacModifiers
{
    private const ulong ShiftFlag = 0x20000, ControlFlag = 0x40000, OptionFlag = 0x80000, CommandFlag = 0x100000;
    private const int CombinedSessionState = 0;

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern ulong CGEventSourceFlagsState(int stateId);

    // What macOS says is down now. Anywhere else, or if it can't be asked, everything counts as down, so the window's own
    // key events decide as they always did.
    public readonly record struct State(bool Shift, bool Control, bool Option, bool Command)
    {
        public static readonly State Unknown = new(true, true, true, true);

        // Control or Command: the editor treats them alike for shortcuts, and ImGui swaps them on a Mac.
        public bool ControlOrCommand => Control || Command;
    }

    public static State Read()
    {
        if (!OperatingSystem.IsMacOS()) return State.Unknown;
        try
        {
            ulong down = CGEventSourceFlagsState(CombinedSessionState);
            return new State((down & ShiftFlag) != 0, (down & ControlFlag) != 0, (down & OptionFlag) != 0, (down & CommandFlag) != 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return State.Unknown;
        }
    }
}
