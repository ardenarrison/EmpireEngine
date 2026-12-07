namespace Editor;

// Helpers for the scripts a project keeps in its Scripts folder.
public static class ScriptFiles
{
    // Turns any text into a valid C# class name: letters, digits and underscores, starting with a letter.
    public static string ToClassName(string text)
    {
        string name = new string(text.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        if (name.Length == 0)
            return "";
        // A digit can't start a name, and a keyword such as "class" would stop every script in the project compiling.
        if (char.IsDigit(name[0]) || Keywords.Contains(name))
            name = "_" + name;
        return name;
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "record", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while",
    };

    // A script's text with its class renamed, so it still matches the file's name.
    public static string RenameClass(string text, string oldName, string newName) =>
        System.Text.RegularExpressions.Regex.Replace(text, $@"\b(class|struct)(\s+){System.Text.RegularExpressions.Regex.Escape(oldName)}\b", $"$1$2{newName}");

    // Creates Scripts/<name>.cs with a starter template, unless the file already exists.
    public static void Create(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, name + ".cs");
        if (File.Exists(path))
            return;

        File.WriteAllText(path, $$"""
            // Runs every frame while the scene plays. The class name must match this file name.
            public class {{name}} : Behaviour
            {
                public override void Update()
                {
                }
            }
            """);
    }
}
