using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlassFolder.Models;

namespace GlassFolder.Services;

/// <summary>
/// 配置持久化：单个 JSON 文件。
/// 便携模式（exe 同目录存在 portable.marker）时写到 exe 目录，否则写到 %APPDATA%\GlassFolder。
/// 写入采用「临时文件 + 原子替换」，避免断电或崩溃损坏配置。
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 让中文名称直接以 UTF-8 写入，配置文件肉眼可读
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();

    public string FilePath { get; }

    public ConfigStore(string? overridePath = null)
    {
        FilePath = overridePath ?? ResolveDefaultPath();
    }

    private static string ResolveDefaultPath()
    {
        try
        {
            var exeDir = AppContext.BaseDirectory;
            if (File.Exists(System.IO.Path.Combine(exeDir, "portable.marker")))
            {
                return System.IO.Path.Combine(exeDir, "config.json");
            }
        }
        catch
        {
            // 忽略：回退到 AppData
        }

        var dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassFolder");
        return System.IO.Path.Combine(dir, "config.json");
    }

    /// <summary>读取配置；文件不存在返回 null（首次运行）。</summary>
    public AppConfig? Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var json = File.ReadAllText(FilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return JsonSerializer.Deserialize<AppConfig>(json, Options);
            }
            catch (Exception ex)
            {
                Log.Warn($"配置读取失败，使用空配置：{ex.Message}");
                return null;
            }
        }
    }

    /// <summary>写入配置；成功返回 true，失败返回 false（调用方可稍后重试）。</summary>
    public bool Save(AppConfig config)
    {
        lock (_gate)
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var json = JsonSerializer.Serialize(config, Options);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));

                if (File.Exists(FilePath))
                {
                    File.Replace(tmp, FilePath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, FilePath);
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"配置写入失败：{ex.Message}");
                return false;
            }
        }
    }
}

/// <summary>极简文件日志，仅用于诊断；超过 512KB 自动截断。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _enabled = true;

    public static void Init(string? path, bool enabled = true)
    {
        _path = path;
        _enabled = enabled;
    }

    public static void Info(string message) => Write("INFO ", message);
    public static void Warn(string message) => Write("WARN ", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : message + " :: " + ex);

    private static void Write(string level, string message)
    {
        if (!_enabled || _path is null) return;
        try
        {
            lock (Gate)
            {
                var dir = System.IO.Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var info = new FileInfo(_path);
                if (info.Exists && info.Length > 512 * 1024)
                {
                    var lines = File.ReadAllLines(_path);
                    File.WriteAllLines(_path, lines.Skip(Math.Max(0, lines.Length - 400)));
                }

                File.AppendAllText(_path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
