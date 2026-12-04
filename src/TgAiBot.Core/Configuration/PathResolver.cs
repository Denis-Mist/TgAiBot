namespace TgAiBot.Core.Configuration;

/// <summary>Resolves relative paths from configuration against the application folder.</summary>
public static class PathResolver
{
    public static string Resolve(string path, string? baseDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.IsPathRooted(path)
            ? path
            : Path.GetFullPath(Path.Combine(baseDirectory ?? AppContext.BaseDirectory, path));
    }
}
