using Engine.Core.Scripting;

namespace Engine.Core.Scene;

// A keyboard on the screen for typing in a text field with a controller, laid out like the Nintendo Switch's. A script opens
// it for a field with TextField.OpenKeyboard() (for example when the player presses A on the field); GameUi then reads the
// controller for it while it is open, and Engine.Brutal's UiRenderer draws it over the game.
//
//     D-pad / left stick  pick a key            A (East)    type the key
//     B (South)           delete; closes the keyboard when the field is already empty
//     Y (West)            space                 L           shift
//     + (Start)           OK: submits the field, as Enter does
//
// A physical keyboard keeps working while it is open. Buttons are by position, as GamepadButton is: A is the right one.
public static class OnScreenKeyboard
{
    public enum KeyKind { Character, Shift, Space, Delete, Done }

    public readonly record struct Key(string Lower, string Upper, KeyKind Kind, int Column, int Span)
    {
        public string Caption(bool shift) => Kind switch
        {
            KeyKind.Shift => "Shift",
            KeyKind.Space => "Space",
            KeyKind.Delete => "Delete",
            KeyKind.Done => "OK",
            _ => shift ? Upper : Lower,
        };
    }

    public const int Columns = 11;

    // Rows of keys, top to bottom. Each key covers Span of the Columns, starting at Column.
    public static IReadOnlyList<IReadOnlyList<Key>> Layout { get; } = BuildLayout();

    private static List<IReadOnlyList<Key>> BuildLayout()
    {
        var rows = new List<IReadOnlyList<Key>>();
        foreach (string chars in new[] { "1234567890-", "qwertyuiop/", "asdfghjkl:'", "zxcvbnm,.?!" })
        {
            const string shifted = "!@#$%^&*()_" + "QWERTYUIOP\\" + "ASDFGHJKL;\"" + "ZXCVBNM<>/~";
            int offset = rows.Count * Columns;
            rows.Add(chars.Select((ch, i) => new Key(ch.ToString(),
                char.IsLetter(ch) ? char.ToUpperInvariant(ch).ToString() : shifted[offset + i].ToString(),
                KeyKind.Character, i, 1)).ToList());
        }
        rows.Add(new List<Key>
        {
            new("", "", KeyKind.Shift, 0, 2),
            new(" ", " ", KeyKind.Space, 2, 5),
            new("", "", KeyKind.Delete, 7, 2),
            new("", "", KeyKind.Done, 9, 2),
        });
        return rows;
    }

    private const float RepeatDelay = 0.38f, RepeatInterval = 0.085f;

    // The text field it types into while open, else null.
    public static UiElement? Field { get; private set; }
    public static bool IsOpen => Field is not null;

    // The picked key, as a row of Layout and an index into that row.
    public static int Row { get; private set; }
    public static int Index { get; private set; }

    // Shift is on: the next letter comes out as a capital. It turns itself on at the start of an empty field and off after
    // one character, unless the player pressed Shift, which then stays on until pressed again.
    public static bool Shift { get; private set; }
    private static bool _shiftLocked;

    // True on the frame the keyboard closed, so a script reading the controller doesn't take that same press too.
    public static bool ClosedThisFrame { get; private set; }

    private static int _heldDx, _heldDy;
    private static float _repeatTimer;

    public static Key Selected => Layout[Row][Index];

    internal static void Open(UiElement field)
    {
        Field = field;
        Row = 1;
        Index = 0;
        _shiftLocked = false;
        Shift = field.Text.Length == 0;
        _heldDx = _heldDy = 0;
    }

    internal static void Close()
    {
        if (Field is null) return;
        Field = null;
        ClosedThisFrame = true;
    }

    internal static void BeginFrame() => ClosedThisFrame = false;

    // What the controller did this frame to the field's text.
    internal enum Result { None, Submit, Cancel }

    internal static Result Update(System.Text.StringBuilder text, int maxLength)
    {
        Move();

        bool Down(GamepadButton b) => Input.GetGamepadButtonDown(b);
        if (Down(GamepadButton.East)) return Press(Selected, text, maxLength);
        if (Down(GamepadButton.South))
        {
            if (text.Length == 0) return Result.Cancel;
            text.Length--;
        }
        if (Down(GamepadButton.West)) Type(" ", text, maxLength);
        if (Down(GamepadButton.LeftBumper)) ToggleShift();
        if (Down(GamepadButton.Start)) return Result.Submit;
        return Result.None;
    }

    private static Result Press(Key key, System.Text.StringBuilder text, int maxLength)
    {
        switch (key.Kind)
        {
            case KeyKind.Shift: ToggleShift(); break;
            case KeyKind.Delete: if (text.Length > 0) text.Length--; break;
            case KeyKind.Done: return Result.Submit;
            default: Type(key.Caption(Shift), text, maxLength); break;
        }
        return Result.None;
    }

    private static void Type(string s, System.Text.StringBuilder text, int maxLength)
    {
        if (text.Length + s.Length > maxLength) return;
        text.Append(s);
        if (!_shiftLocked) Shift = false;
    }

    private static void ToggleShift()
    {
        Shift = !Shift;
        _shiftLocked = Shift;
    }

    // The D-pad or left stick moves the pick, once per press and then repeating while held. It wraps around the edges.
    private static void Move()
    {
        int dx = 0, dy = 0;
        if (Input.GetGamepadButton(GamepadButton.DpadLeft)) dx--;
        if (Input.GetGamepadButton(GamepadButton.DpadRight)) dx++;
        if (Input.GetGamepadButton(GamepadButton.DpadUp)) dy--;
        if (Input.GetGamepadButton(GamepadButton.DpadDown)) dy++;
        if (dx == 0 && dy == 0)
        {
            float x = Input.GetGamepadAxis(GamepadAxis.LeftX), y = Input.GetGamepadAxis(GamepadAxis.LeftY);
            if (MathF.Abs(x) > 0.55f && MathF.Abs(x) >= MathF.Abs(y)) dx = MathF.Sign(x);
            else if (MathF.Abs(y) > 0.55f) dy = -MathF.Sign(y);   // the stick's up is positive
        }

        bool step;
        if (dx != _heldDx || dy != _heldDy)
        {
            step = dx != 0 || dy != 0;
            _repeatTimer = RepeatDelay;
        }
        else if (dx != 0 || dy != 0)
        {
            _repeatTimer -= Time.unscaledDeltaTime;
            step = _repeatTimer <= 0f;
            if (step) _repeatTimer += RepeatInterval;
        }
        else step = false;
        _heldDx = dx;
        _heldDy = dy;
        if (!step) return;

        if (dx != 0)
        {
            int count = Layout[Row].Count;
            Index = (Index + dx + count) % count;
        }
        if (dy != 0)
        {
            // Keep to the same spot across: the key in the next row under the middle of this one.
            var key = Selected;
            float middle = key.Column + key.Span / 2f;
            Row = (Row + dy + Layout.Count) % Layout.Count;
            var row = Layout[Row];
            Index = 0;
            for (int i = 0; i < row.Count; i++)
                if (middle >= row[i].Column && middle < row[i].Column + row[i].Span) { Index = i; break; }
            if (middle >= Columns) Index = row.Count - 1;
        }
    }
}
