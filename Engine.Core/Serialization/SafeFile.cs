namespace Engine.Core.Serialization;

public static class SafeFile
{
    // Writes to a temporary file beside the target and then swaps it in, so a crash or a full disk mid-write leaves the old file intact.
    public static void WriteAllText(string path, string text)
    {
        string temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
