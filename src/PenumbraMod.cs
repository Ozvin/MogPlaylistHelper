using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MogPlaylistHelper;

/// <summary>Penumbra mod 的一条"歌曲"选项（Options 里映射 .scd 的那条）</summary>
public sealed class SongOption
{
    public string GroupName = "";
    public string OptionName = "";
    public string OptionId = "";
    /// <summary>被替换的游戏内虚拟路径，例如 sound/guitar.scd、vfx/mus1.scd、sound/dam.scd</summary>
    public string VirtualPath = "";
    /// <summary>mod 内的实际文件路径，例如 Sound\Z-Meme\xxx.scd</summary>
    public string ScdRelativePath = "";

    public string Display => OptionName;
    public override string ToString() => OptionName;
}

/// <summary>Penumbra mod 的一个分组（Group）</summary>
public sealed class ModGroup
{
    public string Name = "";
    public int Priority;
    public int OptionCount;
    public int SongCount;
    public bool IsPlaylist => SongCount > 0;
}

/// <summary>读取 / 修改 Penumbra mod 的 meta.json</summary>
public sealed class PenumbraMod
{
    public string Directory = "";
    public string MetaPath = "";
    public string Name = "";
    public string Author = "";
    public readonly List<ModGroup> Groups = new();
    public readonly List<SongOption> Songs = new();

    private JsonObject _root = null!;
    private Encoding _encoding = new UTF8Encoding(false);

    public static IEnumerable<string> FindMods(string penumbraRoot)
    {
        if (!System.IO.Directory.Exists(penumbraRoot)) yield break;
        foreach (var dir in System.IO.Directory.EnumerateDirectories(penumbraRoot))
        {
            var meta = Path.Combine(dir, "meta.json");
            if (File.Exists(meta)) yield return dir;
        }
    }

    public static PenumbraMod Load(string modDir)
    {
        var mod = new PenumbraMod { Directory = modDir, MetaPath = Path.Combine(modDir, "meta.json") };
        mod.Reload();
        return mod;
    }

    public void Reload()
    {
        var raw = File.ReadAllBytes(MetaPath);
        var json = Decode(raw, out _encoding);

        _root = JsonNode.Parse(json, null, new JsonDocumentOptions { AllowTrailingCommas = true })?.AsObject()
                ?? throw new Exception("meta.json 解析失败");

        Name = _root["Name"]?.GetValue<string>() ?? Path.GetFileName(Directory);
        Author = _root["Author"]?.GetValue<string>() ?? "";

        Groups.Clear();
        Songs.Clear();

        var groups = _root["Groups"] as JsonArray;
        if (groups == null) return;

        foreach (var g in groups)
        {
            if (g is not JsonObject go) continue;
            var gname = go["Name"]?.GetValue<string>() ?? "";
            var options = go["Options"] as JsonArray;

            var mg = new ModGroup
            {
                Name = gname,
                Priority = go["Priority"]?.GetValue<int>() ?? 0,
                OptionCount = options?.Count ?? 0
            };

            if (options != null)
            {
                foreach (var o in options)
                {
                    if (o is not JsonObject oo) continue;
                    var oname = oo["Name"]?.GetValue<string>() ?? "";
                    var files = oo["Files"] as JsonObject;
                    if (files == null) continue;

                    // 只取该选项的第一条 .scd 作为这首「歌」的重定向
                    // （音乐类 mod 都是「每个选项 → 一个固定虚拟路径 → 一个 scd」）
                    string? vpath = null;
                    string? rel = null;
                    foreach (var kv in files)
                    {
                        var target = kv.Value?.GetValue<string>();
                        if (string.IsNullOrEmpty(target)) continue;
                        if (!target.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) continue;
                        vpath = kv.Key;
                        rel = target;
                        break;
                    }

                    if (vpath != null && rel != null)
                    {
                        Songs.Add(new SongOption
                        {
                            GroupName = gname,
                            OptionName = oname,
                            OptionId = oo["Id"]?.GetValue<string>() ?? "",
                            VirtualPath = vpath,
                            ScdRelativePath = rel
                        });
                        mg.SongCount++;
                    }
                }
            }

            Groups.Add(mg);
        }
    }

    /// <summary>把 mod 内的相对路径解析成绝对路径</summary>
    public string ResolvePath(string rel)
        => Path.Combine(Directory, rel.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

    public IEnumerable<SongOption> SongsIn(string groupName)
        => Songs.Where(s => s.GroupName == groupName);

    /// <summary>取该歌单现有歌曲所在的目录（用于新歌落到同一个文件夹）</summary>
    public string? PlaylistFolder(string groupName)
    {
        foreach (var s in SongsIn(groupName))
        {
            var p = s.ScdRelativePath.Replace('/', '\\');
            var idx = p.LastIndexOf('\\');
            if (idx > 0) return p[..idx];
        }
        return null;
    }

    /// <summary>该歌单里出现过的虚拟路径（音乐 mod 通常只有 1 个固定值）</summary>
    public List<string> PlaylistVirtualPaths(string groupName)
        => SongsIn(groupName)
            .Select(s => s.VirtualPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// 新歌的落地路径：放进该歌单现有歌曲所在的文件夹，文件名 = 歌曲名。
    /// 和吉他 mod 完全一样，不再猜别的目录结构。
    /// </summary>
    public string BuildNewSongPath(string groupName, string songName)
    {
        var safe = SanitizeFileName(songName);
        var songs = SongsIn(groupName).ToList();
        if (songs.Count == 0) return $"Sound\\{safe}.scd";

        string DirOf(SongOption s) => Path.GetDirectoryName(s.ScdRelativePath.Replace('/', '\\')) ?? "";

        var dirs = songs.Select(DirOf).Where(d => !string.IsNullOrEmpty(d)).ToList();
        if (dirs.Count == 0) return $"{safe}.scd";

        var folder = dirs[0];

        // 若每首歌各占一个子文件夹（例如 vfx\songs\4am\boom.scd），
        // 就退到歌单那一层，避免把新歌塞进别人的歌曲文件夹
        if (dirs.Distinct(StringComparer.OrdinalIgnoreCase).Count() == songs.Count && songs.Count > 1)
        {
            var parent = Path.GetDirectoryName(folder);
            if (!string.IsNullOrEmpty(parent)) folder = parent;
        }

        return $"{folder}\\{safe}.scd";
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "untitled";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in name) sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var s = sb.ToString().Trim();
        return string.IsNullOrEmpty(s) ? "untitled" : s;
    }

    /// <summary>新增一条歌曲选项</summary>
    public void AddSong(string groupName, string songName, string scdRelativePath, string virtualPath)
    {
        var groups = _root["Groups"] as JsonArray ?? throw new Exception("meta.json 缺少 Groups");
        JsonObject? target = null;
        foreach (var g in groups)
            if (g is JsonObject go && (go["Name"]?.GetValue<string>() ?? "") == groupName) { target = go; break; }

        if (target == null)
        {
            target = new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = Guid.NewGuid().ToString(),
                ["Name"] = groupName,
                ["Priority"] = 5,
                ["Options"] = new JsonArray()
            };
            groups.Add(target);
        }

        var options = target["Options"] as JsonArray ?? new JsonArray();
        target["Options"] = options;

        foreach (var o in options)
            if (o is JsonObject oo && (oo["Name"]?.GetValue<string>() ?? "") == songName)
                return; // 已存在

        options.Add(new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString(),
            ["Name"] = songName,
            ["Files"] = new JsonObject { [virtualPath] = scdRelativePath }
        });

        Save();
        Reload();
    }

    /// <summary>
    /// 替换某条歌曲：可同时改名、改 .scd 指向。
    /// newOptionName 为 null 表示不改名。
    /// </summary>
    public void ReplaceSong(string groupName, string optionName, string newScdRelativePath,
                            string virtualPath, string? newOptionName = null)
    {
        var options = FindOptions(groupName) ?? throw new Exception($"找不到分组「{groupName}」");

        var target = newOptionName?.Trim();
        if (!string.IsNullOrEmpty(target) && target != optionName)
        {
            // 重名检查
            foreach (var o in options)
            {
                if (o is not JsonObject other) continue;
                if ((other["Name"]?.GetValue<string>() ?? "") == target)
                    throw new Exception($"歌单里已经有同名歌曲「{target}」");
            }
        }

        foreach (var o in options)
        {
            if (o is not JsonObject oo) continue;
            if ((oo["Name"]?.GetValue<string>() ?? "") != optionName) continue;

            if (!string.IsNullOrEmpty(target))
                oo["Name"] = target;

            var files = oo["Files"] as JsonObject ?? new JsonObject();
            oo["Files"] = files;
            files[virtualPath] = newScdRelativePath;

            Save();
            Reload();
            return;
        }
        throw new Exception($"分组「{groupName}」里找不到歌曲「{optionName}」");
    }

    /// <summary>删除某条歌曲选项</summary>
    public void RemoveSong(string groupName, string optionName)
    {
        var options = FindOptions(groupName) ?? throw new Exception($"找不到分组「{groupName}」");

        JsonNode? hit = null;
        foreach (var o in options)
        {
            if (o is JsonObject oo && (oo["Name"]?.GetValue<string>() ?? "") == optionName) { hit = o; break; }
        }
        if (hit == null) throw new Exception($"分组「{groupName}」里找不到歌曲「{optionName}」");

        options.Remove(hit);
        Save();
        Reload();
    }

    private JsonArray? FindOptions(string groupName)
    {
        var groups = _root["Groups"] as JsonArray;
        if (groups == null) return null;
        foreach (var g in groups)
            if (g is JsonObject go && (go["Name"]?.GetValue<string>() ?? "") == groupName)
                return go["Options"] as JsonArray;
        return null;
    }

    public void Save()
    {
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var text = _root.ToJsonString(opts);

        for (int i = 0; i < 10; i++)
        {
            try
            {
                File.WriteAllText(MetaPath, text, _encoding);
                return;
            }
            catch (IOException)
            {
                System.Threading.Thread.Sleep(300);
            }
        }
        File.WriteAllText(MetaPath, text, _encoding);
    }

    private static string Decode(byte[] raw, out Encoding encoding)
    {
        var strict = new UTF8Encoding(false, true);
        try
        {
            var t = strict.GetString(raw);
            encoding = new UTF8Encoding(false);
            return Strip(t);
        }
        catch (DecoderFallbackException) { }

        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var gbk = Encoding.GetEncoding(936);
            encoding = gbk;
            return Strip(gbk.GetString(raw));
        }
        catch
        {
            encoding = new UTF8Encoding(false);
            return Strip(Encoding.UTF8.GetString(raw));
        }
    }

    private static string Strip(string s)
        => s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s;
}