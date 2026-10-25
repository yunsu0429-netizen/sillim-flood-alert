using System.Text;

namespace SillimFlood;

/// <summary>파일 로그 (%APPDATA%\SillimFlood\logs\yyyyMMdd.log). 예외 없이 끝났다고 의도대로 된 것이 아니므로 단계마다 남긴다.</summary>
public static class Log
{
    static readonly object Gate = new();

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "logs");

    public static string FilePath => Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd}.log");

    public static void Info(string msg) => Write("INFO", msg);

    public static void Warn(string msg) => Write("WARN", msg);

    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex == null ? msg : $"{msg}\n{ex}");

    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // 로그 실패가 명령을 멈추게 하지 않는다
        }
    }
}
