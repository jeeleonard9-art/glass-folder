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

    /// <summary>最近一次 Load 是否因为文件损坏/无法解析而失败（区别于「文件不存在」的首次运行）。</summary>
    public bool LastLoadFailed { get; private set; }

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

    /// <summary>读取配置；文件不存在返回 null（首次运行）。损坏时备份原文件并返回 null，同时置 LastLoadFailed。</summary>
    public AppConfig? Load()
    {
        lock (_gate)
        {
            LastLoadFailed = false;
            try
            {
                if (!File.Exists(FilePath)) return null;
                var json = File.ReadAllText(FilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    LastLoadFailed = true;
                    BackupCorruptFile();
                    Log.Warn("配置文件为空，已备份并使用空配置");
                    return null;
                }

                var config = JsonSerializer.Deserialize<AppConfig>(json, Options);
                if (config is null)
                {
                    LastLoadFailed = true;
                    BackupCorruptFile();
                    Log.Warn("配置文件无法解析，已备份并使用空配置");
                    return null;
                }

                Normalize(config);
                return config;
            }
            catch (Exception ex)
            {
                LastLoadFailed = true;
                BackupCorruptFile();
                Log.Warn($"配置读取失败，已备份损坏文件：{ex.Message}");
                return null;
            }
        }
    }

    /// <summary>把 JSON 里的 null 列表收成空列表，避免启动时 NullReferenceException。</summary>
    public static void Normalize(AppConfig config)
    {
        config.Theme ??= "auto";
        config.Folders ??= new List<FolderModel>();
        config.Folders.RemoveAll(folder => folder is null);
        foreach (var folder in config.Folders)
        {
            folder.Items ??= new List<AppItem>();
            folder.Items.RemoveAll(item => item is null);
            if (string.IsNullOrWhiteSpace(folder.Id))
                folder.Id = Guid.NewGuid().ToString("N");
        }
    }

    private void BackupCorruptFile()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var backup = FilePath + ".corrupt";
            File.Copy(FilePath, backup, overwrite: true);
            Log.Warn($"已备份损坏的配置到 {backup}");
        }
        catch (Exception ex)
        {
            Log.Warn($"备份损坏配置失败：{ex.Message}");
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
                try
                {
                    var tmp = FilePath + ".tmp";
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch
                {
                    // 残留临时文件不影响下次重试
                }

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
