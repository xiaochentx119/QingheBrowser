using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Qinghe.Core;

/// <summary>Small, dependency-free JSON persistence with atomic writes.</summary>
internal static class JsonStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    public static T Load<T>(string path, Func<T> factory) where T : class
    {
        try
        {
            if (!File.Exists(path)) return factory();
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return factory();
            return JsonSerializer.Deserialize<T>(text, Options) ?? factory();
        }
        catch (Exception ex)
        {
            Log.Warn("读取 " + Path.GetFileName(path) + " 失败: " + ex.Message);
            TryBackup(path);
            return factory();
        }
    }

    public static void Save<T>(string path, T value)
    {
        string json;
        try { json = JsonSerializer.Serialize(value, Options); }
        catch (Exception ex) { Log.Error("序列化 " + Path.GetFileName(path) + " 失败", ex); return; }
        Save(path, json);
    }

    /// <summary>Writes an already-serialised document (used when the caller must serialise under a lock).</summary>
    public static void Save(string path, string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            // File.Move(overwrite) is atomic enough on NTFS and avoids File.Replace quirks
            // when the destination lives on a network share.
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            Log.Error("写入 " + Path.GetFileName(path) + " 失败", ex);
        }
    }

    private static void TryBackup(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Copy(path, path + ".bad", true);
        }
        catch { }
    }
}
