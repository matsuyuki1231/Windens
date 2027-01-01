using Windens.Input;

namespace Windens.Service;

/// <summary>不具合を調べるための記録。入力の内容は決して書かない。</summary>
internal static class Log
{
    private const long MaxSize = 256 * 1024;
    private static readonly string FilePath = Path.Combine(Installation.Folder, "service.log");

    public static void Write(string message)
    {
        try
        {
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxSize) File.Delete(FilePath);
            File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
