using System.IO;
using System.Text.Json;

namespace LocalWhiteboard;

internal sealed record UserPreferences(Guid? LastNotebook = null, bool ToolsOnLeft = false,
    bool TouchNavigation = true, bool FingerDrawing = false)
{
    public static UserPreferences Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Write(string path)
    {
        try
        {
            var pending = path + ".writing";
            File.WriteAllText(pending, JsonSerializer.Serialize(this));
            File.Move(pending, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
