using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using NAudio.Vorbis;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MogPlaylistHelper;

public sealed class MainWindow : Window
{
    private const string NewSongLabel = "＋ 新建歌曲";

    // 运行期由插件配置目录推导，不含任何硬编码的本机路径
    private static string _workDir = "";
    private static string _binDir = "";
    private static string BundledFfmpeg => Path.Combine(_binDir, "ffmpeg.exe");

    private static readonly Vector4 ColOk = new(0.45f, 0.95f, 0.55f, 1f);
    private static readonly Vector4 ColWarn = new(1.00f, 0.78f, 0.30f, 1f);
    private static readonly Vector4 ColErr = new(1.00f, 0.40f, 0.40f, 1f);
    private static readonly Vector4 ColDim = new(0.62f, 0.62f, 0.65f, 1f);
    private static readonly Vector4 ColHint = new(0.42f, 0.42f, 0.46f, 1f);
    /// <summary>灰绿色，用于进度百分比</summary>
    private static readonly Vector4 ColProgress = new(0.58f, 0.74f, 0.58f, 1f);

    private readonly IDalamudPluginInterface _pi;
    private readonly PluginConfig _config;
    private string _penumbraRoot = "";

    private sealed class ModEntry
    {
        public string Dir = "";
        public string Name = "";
        public string Display => string.IsNullOrWhiteSpace(Name) ? Path.GetFileName(Dir) : Name;
    }

    // ① mod
    private List<ModEntry> _mods = new();
    private string _modFilter = "";
    private string _modDir = "";
    private bool _modsLoading;
    private PenumbraMod? _mod;

    // ② 歌单
    private List<ModGroup> _playlists = new();
    private int _playlistSel = -1;

    // ③ 歌曲
    private List<SongOption?> _songItems = new();
    private int _songSel = 0;
    private string _songFilter = "";

    // 待执行
    private enum PendingKind { None, NewSong, Replace, Delete }
    private PendingKind _pending = PendingKind.None;
    private string _pendingFile = "";
    private string _pendingNewName = "";
    private SongOption? _pendingTarget;
    private bool _armed;

    // ffmpeg 依赖状态
    private enum FfState { Checking, Missing, Installing, Ready }
    private volatile FfState _ffState = FfState.Checking;
    private string _ffPath = "";
    private bool _ffBlocked;   // 用户点过导入且被 ffmpeg 拦下 → 按钮切成「安装 ffmpeg」

    // 新建时的自动名（来自文件名）与用户自定义名
    private string _pendingAutoName = "";
    private string _pendingRename = "";   // 替换时的目标名字
    private int _newVirtualPathSel;        // 新建时选中的虚拟路径

    // 状态
    private string _status = "";
    private bool _failed;
    private volatile bool _busy;
    private float _progress;
    private readonly object _lock = new();

    // 播放
    private WaveOutEvent? _waveOut;
    private NAudio.Wave.WaveStream? _reader;
    private bool _playing;
    private string? _playingSongKey;

    // 状态文字跑马灯
    private float _marqueeTime;
    private string _marqueeText = "";

    public MainWindow(IDalamudPluginInterface pi) : base("莫古的歌单助手", ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar)
    {
        _pi = pi;

        // 工作目录与 ffmpeg 目录都从插件配置目录派生（不写死任何本机路径）
        var cfgDir = pi.GetPluginConfigDirectory();
        _workDir = Path.Combine(cfgDir, "work");
        _binDir = Path.Combine(cfgDir, "bin");

        _config = pi.GetPluginConfig() as PluginConfig ?? new PluginConfig();
        _penumbraRoot = ResolvePenumbraRoot(pi, _config);

        Size = new Vector2(240, 350);
        SizeCondition = ImGuiCond.Always;
        ReloadModsAsync();
        DetectFfmpegAsync();
    }

    /// <summary>
    /// 找 Penumbra 的 mod 根目录：配置 → Penumbra 自己的配置 → 常见位置。
    /// 全都找不到时用户可以用界面上的「选择目录」按钮手动指定。
    /// </summary>
    private static string ResolvePenumbraRoot(IDalamudPluginInterface pi, PluginConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.PenumbraRoot) && Directory.Exists(cfg.PenumbraRoot))
            return cfg.PenumbraRoot;

        // 1) 读 Penumbra 自己的配置（同层 pluginConfigs 目录下）
        try
        {
            var pluginConfigs = Path.GetDirectoryName(pi.GetPluginConfigDirectory());
            if (!string.IsNullOrEmpty(pluginConfigs))
            {
                var p = Path.Combine(pluginConfigs, "Penumbra", "config", "penumbra.json");
                if (File.Exists(p))
                {
                    var node = JsonNode.Parse(File.ReadAllText(p));
                    var dir = node?["ModDirectory"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    {
                        cfg.PenumbraRoot = dir!;
                        try { pi.SavePluginConfig(cfg); } catch { }
                        return dir!;
                    }
                }
            }
        }
        catch { }

        // 2) 常见位置
        try
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var guess = Path.Combine(docs, "Penumbra");
            if (Directory.Exists(guess)) return guess;
        }
        catch { }

        return "";
    }

    public override void Draw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8, 5));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4, 2));

        DrawTopHint();
        ImGui.Separator();

        DrawModSection();
        DrawPlaylistSection();
        DrawSongSection();

        DrawActionRow();
        DrawPendingInfo();

        DrawBottomBar();

        ImGui.PopStyleVar(2);
    }

    // ================= ① Mod =================
    private void DrawModSection()
    {
        // 标题行：左灰蓝标题 + 右侧灰色数量
        SectionLabelWithRight(
            "选择音乐MOD",
            _mod == null ? null : $"{_mod.Groups.Count} 组 / {_mod.Songs.Count} 首",
            ColDim);

        var filtered = FilteredMods();
        var names = filtered.Select(m => m.Display).ToArray();
        int sel = filtered.FindIndex(m => m.Dir == _modDir);
        var preview = sel >= 0 && sel < names.Length ? names[sel] : (_modsLoading ? "载入中..." : "选择 mod...");

        ImGui.SetNextItemWidth(-1);
        if (SearchableCombo("mod", preview, names, ref sel, ref _modFilter) && sel >= 0)
        {
            _modDir = filtered[sel].Dir;
            LoadMod(_modDir);
        }

        // 没找到任何 mod（自动探测失败）→ 让用户手动指定目录
        if (_mods.Count == 0 && !_modsLoading)
        {
            if (ImGui.Button("选择 Mod 目录", new Vector2(-1, 24)))
                PickModFolder();
        }
    }

    private void PickModFolder()
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择 Penumbra 的 Mod 目录（里面有各个 mod 文件夹）",
                UseDescriptionForTitle = true
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;

            _penumbraRoot = dlg.SelectedPath;
            _config.PenumbraRoot = _penumbraRoot;
            try { _pi.SavePluginConfig(_config); } catch { }

            _mods = new List<ModEntry>();
            _modDir = "";
            ReloadModsAsync();
            SetStatus("已设置 Mod 目录");
        }
        catch (Exception ex)
        {
            SetStatus("设置失败：" + ex.Message, true);
        }
    }

    private List<ModEntry> FilteredMods()
    {
        var q = _modFilter.Trim();
        return string.IsNullOrEmpty(q)
            ? _mods
            : _mods.Where(m => m.Display.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void DetectFfmpegAsync()
    {
        Task.Run(() =>
        {
            try
            {
                var p = FindFfmpeg();
                _ffPath = p;
                _ffState = string.IsNullOrEmpty(p) ? FfState.Missing : FfState.Ready;
            }
            catch
            {
                _ffState = FfState.Missing;
            }
        });
    }

    private void ReloadModsAsync()
    {
        if (_modsLoading) return;
        _modsLoading = true;

        Task.Run(() =>
        {
            var list = new List<ModEntry>();
            try
            {
                foreach (var dir in PenumbraMod.FindMods(_penumbraRoot))
                {
                    var name = "";
                    try
                    {
                        var meta = Path.Combine(dir, "meta.json");
                        var raw = File.ReadAllBytes(meta);
                        var text = System.Text.Encoding.UTF8.GetString(raw).TrimStart('\uFEFF');
                        var node = JsonNode.Parse(text);
                        name = node?["Name"]?.GetValue<string>() ?? "";
                    }
                    catch { }
                    list.Add(new ModEntry { Dir = dir, Name = name });
                }
            }
            catch { }

            list = list.OrderBy(m => m.Display, StringComparer.OrdinalIgnoreCase).ToList();
            _mods = list;
            _modsLoading = false;
        });
    }

    private void LoadMod(string dir)
    {
        try
        {
            CancelPending();
            StopPlayback();
            _mod = PenumbraMod.Load(dir);
            _playlists = _mod.Groups.Where(g => g.IsPlaylist).ToList();
            _playlistSel = _playlists.Count > 0 ? 0 : -1;
            _songFilter = "";
            RefreshSongs();
            SetStatus("");
        }
        catch (Exception ex)
        {
            _mod = null;
            _playlists.Clear();
            _playlistSel = -1;
            _songItems.Clear();
            SetStatus("载入失败：" + ex.Message, true);
        }
    }

    // ================= ② 歌单 =================
    private void DrawPlaylistSection()
    {
        // 未选 mod 时，②③ 整段不显示
        if (_mod == null) return;

        SectionLabel("选择音乐歌单");

        if (_playlists.Count == 0) { ImGui.TextColored(ColWarn, "   无可识别歌单"); return; }

        if (_playlistSel < 0) _playlistSel = 0;
        var labels = _playlists.Select(g => $"{g.Name}  ({g.SongCount})").ToArray();

        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##playlists", labels[_playlistSel]))
        {
            for (int i = 0; i < labels.Length; i++)
            {
                bool s = i == _playlistSel;
                if (ImGui.Selectable(labels[i], s))
                {
                    _playlistSel = i;
                    CancelPending();
                    StopPlayback();
                    _songFilter = "";
                    RefreshSongs();
                }
                if (s) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
    }

    private ModGroup? CurrentPlaylist
        => _playlistSel >= 0 && _playlistSel < _playlists.Count ? _playlists[_playlistSel] : null;

    private void RefreshSongs()
    {
        _songItems = new List<SongOption?> { null };
        var pl = CurrentPlaylist;
        if (pl != null && _mod != null)
            _songItems.AddRange(_mod.SongsIn(pl.Name).Cast<SongOption?>());
        _songSel = 0;
    }

    // ================= ③ 歌曲 =================
    private void DrawSongSection()
    {
        if (CurrentPlaylist == null) return;

        SectionLabel("新增/选择歌曲");

        var labels = new List<string> { NewSongLabel };
        var map = new List<int> { 0 };
        var q = _songFilter.Trim();
        for (int i = 1; i < _songItems.Count; i++)
        {
            var s = _songItems[i]!;
            if (!string.IsNullOrEmpty(q) && !s.OptionName.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            labels.Add(s.Display);
            map.Add(i);
        }

        int visual = map.IndexOf(_songSel);
        if (visual < 0) visual = 0;

        ImGui.SetNextItemWidth(-1);
        if (SearchableCombo("song", labels[visual], labels.ToArray(), ref visual, ref _songFilter)
            && visual >= 0 && visual < map.Count)
        {
            SelectSong(map[visual]);
        }
    }

    private void SelectSong(int i)
    {
        if (_songSel == i) return;
        _songSel = i;
        CancelPending();
        StopPlayback();
        _pendingNewName = "";
    }

    // ================= 操作行 =================
    private void DrawActionRow()
    {
        if (CurrentPlaylist == null) return;

        var cur = _songSel > 0 ? _songItems[_songSel] : null;
        const float H = 28f;
        const float gap = 8f;

        if (cur == null)
        {
            if (ImGui.Button("选择音乐", new Vector2(96, H)))
            {
                var f = PickAudioFile();
                if (f != null)
                {
                    _pending = PendingKind.NewSong;
                    _pendingFile = f;
                    _pendingTarget = null;
                    _armed = false;
                    _pendingAutoName = Path.GetFileNameWithoutExtension(f);
                    _pendingNewName = "";
                    SetStatus("准备新建");
                }
            }
            return;
        }

        float avail = ImGui.GetContentRegionAvail().X;
        float rightW = 64f * 2 + gap;

        // 左：播放/停止
        DrawPlayButton(cur, new Vector2(38, H));

        // 右：替换 / 删除 右对齐
        float x = avail - rightW;
        if (x > 38 + gap)
        {
            ImGui.SameLine(x);
            if (ImGui.Button("替换", new Vector2(64, H)))
            {
                var f = PickAudioFile();
                if (f != null)
                {
                    _pending = PendingKind.Replace;
                    _pendingFile = f;
                    _pendingTarget = cur;
                    _armed = false;
                    _pendingRename = cur.OptionName;   // 默认保留原名，可改
                    SetStatus("准备替换");
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("删除", new Vector2(64, H)))
            {
                _pending = PendingKind.Delete;
                _pendingTarget = cur;
                _pendingFile = "";
                _armed = false;
                SetStatus("准备删除");
            }
        }
    }

    private void DrawPlayButton(SongOption song, Vector2 size)
    {
        bool playingThis = _playing && _playingSongKey == SongKey(song);
        var icon = playingThis ? FontAwesomeIcon.Stop : FontAwesomeIcon.Play;

        PushIconFont();
        bool clicked = ImGui.Button(icon.ToIconString() + "##pb", size);
        PopIconFont();

        if (clicked)
        {
            if (playingThis) StopPlayback();
            else PreviewExisting(song);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(playingThis ? "停止" : "试听");
    }

    private void PushIconFont()
    {
        try { ImGui.PushFont(UiBuilder.IconFont); } catch { }
    }

    private void PopIconFont()
    {
        try { ImGui.PopFont(); } catch { }
    }

    private static string SongKey(SongOption s) => s.GroupName + "|" + s.OptionName;

    // ================= 待执行提示 =================
    private void DrawPendingInfo()
    {
        if (_pending == PendingKind.None) return;

        switch (_pending)
        {
            case PendingKind.NewSong:
                ImGui.TextColored(ColOk, $"准备新建：{EffectiveNewName()}");
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##newname", "重命名", ref _pendingNewName, 128);

                // 歌单里每条选项对应不同游戏音频时，必须让用户选要顶替哪一条
                var vpaths = CurrentVirtualPaths();
                if (vpaths.Count > 1)
                {
                    _newVirtualPathSel = Math.Clamp(_newVirtualPathSel, 0, vpaths.Count - 1);
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.BeginCombo("##vpath", vpaths[_newVirtualPathSel]))
                    {
                        for (int i = 0; i < vpaths.Count; i++)
                        {
                            if (ImGui.Selectable(vpaths[i], i == _newVirtualPathSel))
                                _newVirtualPathSel = i;
                        }
                        ImGui.EndCombo();
                    }
                }
                break;

            case PendingKind.Replace:
                ImGui.TextColored(ColOk, $"准备替换：{_pendingTarget?.OptionName}  ←  {Path.GetFileName(_pendingFile)}");
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##renameto", "重命名", ref _pendingRename, 128);
                break;

            case PendingKind.Delete:
                ImGui.TextColored(ColOk, $"准备删除：{_pendingTarget?.OptionName}");
                break;
        }
    }

    // ================= 底部固定：导入 + 状态 =================
    private void DrawBottomBar()
    {
        // 预留底部区域：导入按钮 + 状态 + 底部再加一行空白
        float lineH = ImGui.GetTextLineHeight();
        float need = 28f + 5f + lineH + lineH * 0.5f + 6f;
        var avail = ImGui.GetContentRegionAvail();
        if (avail.Y > need)
            ImGui.Dummy(new Vector2(0, avail.Y - need));

        bool canImport = _pending != PendingKind.None && !_busy
                         && (_pending != PendingKind.NewSong || !string.IsNullOrWhiteSpace(EffectiveNewName()));

        // ---- 左下角按钮：正常是「导入」；缺 ffmpeg 时变成「安装 ffmpeg」 ----
        if (_ffBlocked)
        {
            switch (_ffState)
            {
                case FfState.Installing:
                    ImGui.BeginDisabled(true);
                    ImGui.Button("安装中...", new Vector2(88, 28));
                    ImGui.EndDisabled();
                    break;

                case FfState.Ready:
                    _ffBlocked = false;
                    DrawImportButton(canImport);
                    break;

                default: // Missing / Checking
                    if (ImGui.Button("安装 ffmpeg", new Vector2(88, 28)))
                        StartInstallFfmpeg();
                    break;
            }
        }
        else
        {
            DrawImportButton(canImport);
        }

        if (_armed)
        {
            ImGui.SameLine();
            ImGui.TextColored(ColWarn, "你确认要导入吗？");
        }
        else if (_busy || _ffState == FfState.Installing)
        {
            ImGui.SameLine();
            ImGui.TextColored(ColProgress, $"({_progress * 100:F0}%)");
        }

        // 状态文字（超宽时自动左右滚动）
        string text;
        Vector4 col;
        if (_busy) { text = "● 处理中..."; col = ColWarn; }
        else if (string.IsNullOrEmpty(_status)) { text = "○ 就绪"; col = ColDim; }
        else { text = "● " + _status; col = _failed ? ColErr : ColOk; }

        DrawScrollingStatus(text, col);
    }

    /// <summary>状态文字：放不下时自动横向滚动（跑马灯），不换行、不撑破窗口</summary>
    private void DrawScrollingStatus(string text, Vector4 col)
    {
        float availW = ImGui.GetContentRegionAvail().X;
        float lineH = ImGui.GetTextLineHeight();

        var pos = ImGui.GetCursorScreenPos();
        var size = ImGui.CalcTextSize(text);
        var dl = ImGui.GetWindowDrawList();
        uint c = Pack(col);

        if (size.X <= availW)
        {
            dl.AddText(pos, c, text);
            ImGui.Dummy(new Vector2(availW, lineH));
            _marqueeTime = 0f;
            return;
        }

        // 文字变了就重头滚
        if (_marqueeText != text)
        {
            _marqueeText = text;
            _marqueeTime = 0f;
        }
        _marqueeTime += ImGui.GetIO().DeltaTime;

        const float speed = 28f;   // px/s
        const float pause = 1.0f;  // 两端停顿
        float travel = size.X - availW + 8f;
        float cycle = pause * 2f + travel / speed;
        float t = _marqueeTime % cycle;

        float offset;
        if (t < pause) offset = 0f;
        else if (t < pause + travel / speed) offset = (t - pause) * speed;
        else offset = travel;

        dl.PushClipRect(pos, new Vector2(pos.X + availW, pos.Y + lineH), true);
        dl.AddText(new Vector2(pos.X - offset, pos.Y), c, text);
        dl.PopClipRect();

        ImGui.Dummy(new Vector2(availW, lineH));
    }

    private void DrawImportButton(bool canImport)
    {
        ImGui.BeginDisabled(!canImport);
        if (ImGui.Button(_armed ? "确认导入" : "导入", new Vector2(88, 28)))
        {
            if (!_armed)
            {
                _armed = true;
            }
            else
            {
                _armed = false;
                // 需要转码但没有 ffmpeg → 拦下，切成「安装 ffmpeg」
                if (NeedsFfmpeg() && _ffState != FfState.Ready)
                {
                    _ffBlocked = true;
                    SetStatus("没有安装 ffmpeg", true);
                    return;
                }
                ExecuteImport();
            }
        }
        ImGui.EndDisabled();
    }

    // ================= ffmpeg 依赖 =================
    private string ExtensionOfPending()
        => string.IsNullOrEmpty(_pendingFile) ? "" : Path.GetExtension(_pendingFile).ToLowerInvariant();

    /// <summary>删除不需要 ffmpeg；其余（mp3/flac/wav/m4a…）都需要转 OGG</summary>
    private bool NeedsFfmpeg()
        => _pending != PendingKind.Delete && ExtensionOfPending() != ".ogg";

    private void StartInstallFfmpeg()
    {
        _ffState = FfState.Installing;
        _progress = 0f;
        SetStatus("正在安装 ffmpeg...");

        Task.Run(() =>
        {
            try
            {
                var exe = DownloadFfmpeg();
                _ffPath = exe;
                _ffState = FfState.Ready;
                _ffBlocked = false;
                _progress = 1f;
                SetStatus("ffmpeg 已安装");
            }
            catch (Exception ex)
            {
                _ffState = FfState.Missing;
                _progress = 0f;
                SetStatus("安装失败：" + ex.Message, true);
            }
        });
    }

    /// <summary>下载官方静态构建并抽出 ffmpeg.exe 到插件配置目录</summary>
    private string DownloadFfmpeg()
    {
        const string url = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

        Directory.CreateDirectory(_binDir);
        var zipPath = Path.Combine(_workDir, "ffmpeg.zip");
        Directory.CreateDirectory(_workDir);

        SetProgress(0.15f);
        using (var http = new System.Net.Http.HttpClient())
        {
            http.Timeout = TimeSpan.FromMinutes(10);
            using var resp = http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead)
                                .GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength ?? 0;
            using var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            using var dst = File.Create(zipPath);

            var buf = new byte[81920];
            long read = 0;
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n);
                read += n;
                if (total > 0) SetProgress(0.15f + 0.65f * (float)read / total);
            }
        }

        SetProgress(0.85f);
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e =>
            e.FullName.Replace('\\', '/').EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase));

        if (entry == null)
            throw new Exception("压缩包里没找到 ffmpeg.exe");

        var target = BundledFfmpeg;
        if (File.Exists(target)) { try { File.Delete(target); } catch { } }
        using (var es = entry.Open())
        using (var fs = File.Create(target))
            es.CopyTo(fs);

        try { File.Delete(zipPath); } catch { }

        if (!File.Exists(target)) throw new Exception("解压失败");
        SetProgress(1f);
        return target;
    }

    private void ExecuteImport()
    {
        switch (_pending)
        {
            case PendingKind.Delete: RunDelete(); break;
            case PendingKind.NewSong: RunImportNew(); break;
            case PendingKind.Replace: RunImportReplace(); break;
        }
    }

    private string EffectiveNewName()
        => string.IsNullOrWhiteSpace(_pendingNewName) ? _pendingAutoName : _pendingNewName.Trim();

    private void CancelPending()
    {
        _pending = PendingKind.None;
        _pendingFile = "";
        _pendingTarget = null;
        _armed = false;
        if (_ffState == FfState.Ready) _ffBlocked = false;
    }

    // ---------- 删除 ----------
    private void RunDelete()
    {
        var song = _pendingTarget;
        var pl = CurrentPlaylist;
        if (song == null || pl == null || _mod == null) return;

        _busy = true;
        SetStatus("删除中...");
        Task.Run(() =>
        {
            try
            {
                _mod.RemoveSong(pl.Name, song.OptionName);

                // 若该文件已无别处引用，一并删除
                bool used = _mod.Songs.Any(s =>
                    string.Equals(s.ScdRelativePath, song.ScdRelativePath, StringComparison.OrdinalIgnoreCase));
                if (!used)
                {
                    var fabs = _mod.ResolvePath(song.ScdRelativePath);
                    if (File.Exists(fabs)) { try { File.Delete(fabs); } catch { } }
                }

                ReloadKeepPlaylist(pl.Name);
                SetStatus($"已删除 {song.OptionName}");
            }
            catch (Exception ex) { SetStatus("删除失败：" + ex.Message, true); }
            finally { _busy = false; _pending = PendingKind.None; _pendingTarget = null; }
        });
    }

    // ---------- 新建 ----------
    private void RunImportNew()
    {
        var pl = CurrentPlaylist;
        var src = _pendingFile;
        var name = EffectiveNewName();
        if (pl == null || _mod == null || string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(name)) return;

        // 用「当前歌单的第一首歌」当模板，保证新歌的范围/总线/音量跟同歌单一致
        var template = FindTemplate(_mod.SongsIn(pl.Name).FirstOrDefault());

        string newVirtualPath;
        try { newVirtualPath = ResolveNewVirtualPath(); }
        catch (Exception ex) { SetStatus(ex.Message, true); return; }

        _busy = true;
        SetProgress(0f);
        SetStatus("导入中...");

        Task.Run(() =>
        {
            try
            {
                var scd = BuildScd(src, name, template);
                var rel = _mod!.BuildNewSongPath(pl.Name, name);
                var abs = _mod.ResolvePath(rel);
                var parent = Path.GetDirectoryName(abs);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                SetProgress(0.9f);
                File.Copy(scd, abs, overwrite: true);
                TryDelete(scd);

                _mod.AddSong(pl.Name, name, rel, newVirtualPath);
                ReloadKeepPlaylist(pl.Name);

                SetProgress(1f);
                SetStatus($"已新建 {name}");
                _pending = PendingKind.None;
                _pendingFile = "";
                _pendingNewName = "";
            }
            catch (Exception ex) { SetStatus("导入失败：" + ex.Message, true); }
            finally { _busy = false; }
        });
    }

    // ---------- 替换 ----------
    private void RunImportReplace()
    {
        var song = _pendingTarget;
        var pl = CurrentPlaylist;
        var src = _pendingFile;
        if (song == null || pl == null || _mod == null || string.IsNullOrWhiteSpace(src)) return;

        var template = ResolveScd(song) ?? FindTemplate(null);
        var newName = string.IsNullOrWhiteSpace(_pendingRename) ? song.OptionName : _pendingRename.Trim();
        var renamed = newName != song.OptionName;

        _busy = true;
        SetProgress(0f);
        SetStatus(renamed ? "替换并重命名中..." : "替换中...");

        Task.Run(() =>
        {
            try
            {
                var scd = BuildScd(src, newName, template);

                // 只改这条固定的虚拟路径
                var oldRel = song.ScdRelativePath;
                var virtualPath = song.VirtualPath;

                // 新文件名跟着新名字走；没改名就沿用原路径
                var folder = Path.GetDirectoryName(oldRel.Replace('/', '\\'));
                var newRel = string.IsNullOrEmpty(folder)
                    ? $"{Sanitize(newName)}.scd"
                    : $"{folder}\\{Sanitize(newName)}.scd";
                if (!renamed) newRel = oldRel;

                var abs = _mod!.ResolvePath(newRel);
                var parent = Path.GetDirectoryName(abs);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                SetProgress(0.9f);
                File.Copy(scd, abs, overwrite: true);
                TryDelete(scd);

                // 更新 meta.json：改名字 + 改这条虚拟路径的指向
                _mod.ReplaceSong(pl.Name, song.OptionName, newRel, virtualPath, renamed ? newName : null);

                // 改名后清理旧文件（若已无选项引用）
                if (renamed)
                {
                    var oldAbs = _mod.ResolvePath(oldRel);
                    bool stillUsed = _mod.Songs.Any(s =>
                        string.Equals(s.ScdRelativePath, oldRel, StringComparison.OrdinalIgnoreCase));
                    if (!stillUsed && File.Exists(oldAbs) &&
                        !string.Equals(oldAbs, abs, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(oldAbs); } catch { }
                    }
                }

                ReloadKeepPlaylist(pl.Name);
                SetProgress(1f);
                SetStatus(renamed ? $"已替换并改名为 {newName}" : $"已替换 {song.OptionName}");
                _pending = PendingKind.None;
                _pendingTarget = null;
                _pendingFile = "";
                _pendingRename = "";
            }
            catch (Exception ex) { SetStatus("替换失败：" + ex.Message, true); }
            finally { _busy = false; }
        });
    }

    private string BuildScd(string src, string name, string? template)
    {
        if (template == null || !File.Exists(template))
            throw new Exception("找不到可用作模板的 SCD");

        Directory.CreateDirectory(_workDir);
        var safe = Sanitize(name);
        var ogg = Path.Combine(_workDir, safe + ".ogg");
        var scd = Path.Combine(_workDir, safe + ".scd");
        TryDelete(ogg);
        TryDelete(scd);

        SetProgress(0.1f);
        KillAllFfmpeg();

        var ext = Path.GetExtension(src).ToLowerInvariant();
        if (ext == ".ogg") File.Copy(src, ogg, overwrite: true);
        else RunFfmpeg(src, ogg);

        SetProgress(0.6f);
        VerifyOggComplete(ogg);

        SetProgress(0.8f);
        // 音乐模板才整首循环；音效模板保持原样（一次性播放）
        var forceLoop = ScdConverter.IsMusicTemplate(template);
        ScdConverter.GenerateScd(ogg, scd, template, forceLoop);

        TryDelete(ogg);
        return scd;
    }

    // ================= 试听 =================
    private void PreviewExisting(SongOption song)
    {
        try
        {
            if (_mod == null) return;
            var abs = _mod.ResolvePath(song.ScdRelativePath);
            if (!File.Exists(abs)) { SetStatus("文件不存在", true); return; }

            Directory.CreateDirectory(_workDir);
            string playPath;
            var fmt = ScdConverter.GetFormat(abs);

            if (fmt == 0x06)
            {
                // OGG：直接抽出来播
                playPath = Path.Combine(_workDir, "preview.ogg");
                File.WriteAllBytes(playPath, ScdConverter.ExtractOgg(abs));
            }
            else
            {
                // ADPCM / PCM：先包成 WAV
                var wavPath = Path.Combine(_workDir, "preview.wav");
                File.WriteAllBytes(wavPath, ScdConverter.BuildWav(abs));

                if (fmt == 0x01)
                {
                    playPath = wavPath; // PCM 可直接播
                }
                else
                {
                    // MS-ADPCM：借 ffmpeg 转成 PCM
                    if (_ffState != FfState.Ready && string.IsNullOrEmpty(FindFfmpeg()))
                    {
                        SetStatus($"该音效是 {ScdConverter.FormatName(fmt)}，试听需要 ffmpeg", true);
                        return;
                    }
                    var pcmPath = Path.Combine(_workDir, "preview_pcm.wav");
                    TryDelete(pcmPath);
                    RunFfmpegToPcm(wavPath, pcmPath);
                    playPath = pcmPath;
                }
            }

            StopPlayback();
            _reader = playPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                ? new VorbisWaveReader(playPath)
                : new WaveFileReader(playPath);

            _waveOut = new WaveOutEvent();
            _waveOut.Init(_reader);
            _waveOut.PlaybackStopped += (_, _) => { _playing = false; _playingSongKey = null; };
            _waveOut.Play();

            _playing = true;
            _playingSongKey = SongKey(song);
            SetStatus($"正在播放 {song.OptionName}");
        }
        catch (Exception ex)
        {
            StopPlayback();
            SetStatus("试听失败：" + ex.Message, true);
        }
    }

    private void StopPlayback()
    {
        try { _waveOut?.Stop(); } catch { }
        try { _waveOut?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        _waveOut = null;
        _reader = null;
        _playing = false;
        _playingSongKey = null;
    }

    public override void OnClose()
    {
        try { StopPlayback(); } catch { }
        base.OnClose();
    }

    // ================= 辅助 =================
    private void ReloadKeepPlaylist(string playlistName)
    {
        _mod!.Reload();
        var keep = _playlists.FindIndex(g => g.Name == playlistName);
        _playlists = _mod.Groups.Where(g => g.IsPlaylist).ToList();
        _playlistSel = keep >= 0 ? keep : 0;
        RefreshSongs();
    }

    private string? FindTemplate(SongOption? prefer)
    {
        if (_mod == null) return null;

        if (prefer != null)
        {
            var p = ResolveScd(prefer);
            if (p != null) return p;
        }

        var s = _mod.Songs.FirstOrDefault();
        if (s != null)
        {
            var abs = _mod.ResolvePath(s.ScdRelativePath);
            if (File.Exists(abs)) return abs;
        }
        return null;
    }

    private string? ResolveScd(SongOption song)
    {
        if (_mod == null) return null;
        var abs = _mod.ResolvePath(song.ScdRelativePath);
        return File.Exists(abs) ? abs : null;
    }

    /// <summary>当前歌单里所有出现过的虚拟路径</summary>
    private List<string> CurrentVirtualPaths()
    {
        var pl = CurrentPlaylist;
        if (pl == null || _mod == null) return new List<string>();
        return _mod.PlaylistVirtualPaths(pl.Name);
    }

    /// <summary>新建歌曲时要顶替的游戏内音频路径</summary>
    private string ResolveNewVirtualPath()
    {
        var paths = CurrentVirtualPaths();
        if (paths.Count == 0) throw new Exception("该歌单没有可用的游戏音频路径");
        if (paths.Count == 1) return paths[0];
        _newVirtualPathSel = Math.Clamp(_newVirtualPathSel, 0, paths.Count - 1);
        return paths[_newVirtualPathSel];
    }

    private static string? PickAudioFile()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择音乐文件",
            Filter = "音乐文件|*.mp3;*.flac;*.wav;*.ogg;*.m4a|所有文件|*.*"
        };
        return dlg.ShowDialog() == DialogResult.OK ? dlg.FileName : null;
    }

    private void SetStatus(string msg, bool failed = false)
    {
        lock (_lock)
        {
            _status = msg;
            _failed = failed;
        }
    }

    private void SetProgress(float p) => _progress = p;

    // ================= 可搜索下拉框（筛选框固定 + 只列表滚动） =================
    private static bool SearchableCombo(string id, string preview, string[] items, ref int sel, ref string filter)
    {
        var q = filter.Trim();
        float width = ImGui.CalcItemWidth();
        var style = ImGui.GetStyle();
        float rowH = ImGui.GetTextLineHeightWithSpacing();

        int visible = 0;
        for (int i = 0; i < items.Length; i++)
            if (string.IsNullOrEmpty(q) || items[i].Contains(q, StringComparison.OrdinalIgnoreCase)) visible++;

        // 弹窗：宽度=控件宽，高度按可见项数自适应并封顶，避免撑满屏幕
        float headerH = ImGui.GetFrameHeight() + style.ItemSpacing.Y * 2f + 1f;
        float listH = Math.Min(visible, 8) * rowH;
        float popupH = Math.Clamp(headerH + listH + style.WindowPadding.Y * 2f, 66f, 168f);

        ImGui.SetNextWindowSizeConstraints(new Vector2(width, popupH), new Vector2(width, popupH));

        if (!ImGui.BeginCombo("##" + id, preview)) return false;

        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##filter_" + id, "筛选...", ref filter, 64);
        ImGui.Separator();

        bool picked = false;
        float availH = ImGui.GetContentRegionAvail().Y;
        if (availH < rowH) availH = rowH;

        // 列表放进子窗口：只有它滚动，筛选框永远固定在顶部
        ImGui.BeginChild("##l_" + id, new Vector2(0, availH), false);

        for (int i = 0; i < items.Length; i++)
        {
            if (!string.IsNullOrEmpty(q) && !items[i].Contains(q, StringComparison.OrdinalIgnoreCase)) continue;

            bool s = i == sel;
            if (ImGui.Selectable(items[i] + "##it" + id + i, s))
            {
                sel = i;
                filter = "";
                picked = true;
                ImGui.CloseCurrentPopup();
            }
            if (s) ImGui.SetItemDefaultFocus();
        }

        if (items.Length == 0) ImGui.TextColored(ColDim, "  无内容");
        ImGui.EndChild();

        ImGui.EndCombo();
        return picked;
    }

    // ================= 小工具 =================
    /// <summary>顶部提示：颜色很浅、左对齐</summary>
    private static void DrawTopHint()
    {
        ImGui.TextColored(ColHint, "轻松管理你的音乐MOD歌单");
    }

    private static readonly Vector4 ColSection = new(0.62f, 0.70f, 0.82f, 1f);

    /// <summary>灰色分节标题（不加粗）</summary>
    private static void SectionLabel(string text)
        => ImGui.TextColored(ColSection, text);

    /// <summary>分节标题 + 同一行右侧的补充信息（各自颜色）</summary>
    private static void SectionLabelWithRight(string title, string? right, Vector4 rightColor)
    {
        float availW = ImGui.GetContentRegionMax().X;
        ImGui.TextColored(ColSection, title);

        if (string.IsNullOrEmpty(right)) return;

        float rw = ImGui.CalcTextSize(right).X;
        float x = availW - rw;
        if (x > ImGui.GetCursorPosX())
        {
            ImGui.SameLine(x);
            ImGui.TextColored(rightColor, right);
        }
    }

    private static uint Pack(Vector4 c)
        => ((uint)(c.W * 255f) << 24) | ((uint)(c.Z * 255f) << 16) | ((uint)(c.Y * 255f) << 8) | (uint)(c.X * 255f);

    private static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "untitled";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder();
        foreach (var c in name) sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var s = sb.ToString().Trim();
        return string.IsNullOrEmpty(s) ? "untitled" : s;
    }

    private static string FindFfmpeg()
    {
        // 1) 插件自己装的那份
        if (File.Exists(BundledFfmpeg)) return BundledFfmpeg;

        // 2) 常见安装位置（都是通用路径，不含任何本机专属信息）
        var candidates = new List<string>();
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
        }
        catch { }
        try
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            candidates.Add(Path.Combine(pf, "ffmpeg", "bin", "ffmpeg.exe"));
            candidates.Add(Path.Combine(pf, "ffmpeg.exe"));
        }
        catch { }
        try
        {
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            candidates.Add(Path.Combine(pf86, "ffmpeg", "bin", "ffmpeg.exe"));
        }
        catch { }

        foreach (var p in candidates) if (File.Exists(p)) return p;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = "-version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                proc.StandardOutput.ReadToEndAsync();
                proc.StandardError.ReadToEndAsync();
                proc.WaitForExit(5000);
                if (proc.HasExited && proc.ExitCode == 0) return "ffmpeg";
            }
        }
        catch { }
        return "";
    }

    private static void KillAllFfmpeg()
    {
        foreach (var p in Process.GetProcessesByName("ffmpeg"))
        {
            try { p.Kill(); p.WaitForExit(3000); } catch { }
        }
        Thread.Sleep(300);
    }

    /// <summary>把任意音频转成 PCM WAV（用于试听 ADPCM 音效）</summary>
    private static void RunFfmpegToPcm(string input, string output)
    {
        var ff = FindFfmpeg();
        if (string.IsNullOrEmpty(ff)) throw new Exception("未找到 ffmpeg");

        var psi = new ProcessStartInfo
        {
            FileName = ff,
            Arguments = $"-nostdin -hide_banner -loglevel error -y -i \"{input}\" -c:a pcm_s16le \"{output}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        RunProcess(psi, 120_000);
    }

    private static void RunProcess(ProcessStartInfo psi, int timeoutMs)
    {
        Process? proc = null;
        try
        {
            proc = Process.Start(psi) ?? throw new Exception("无法启动 ffmpeg");
            var so = proc.StandardOutput.ReadToEndAsync();
            var se = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(); } catch { }
                throw new Exception("ffmpeg 超时");
            }

            var err = "";
            try { err = se.GetAwaiter().GetResult(); } catch { }
            try { so.GetAwaiter().GetResult(); } catch { }

            if (proc.ExitCode != 0)
                throw new Exception($"ffmpeg 退出码 {proc.ExitCode}：{Truncate(err, 300)}");
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(3000); } } catch { }
                proc.Dispose();
            }
        }
    }

    private static void RunFfmpeg(string input, string output)
    {
        var ff = FindFfmpeg();
        if (string.IsNullOrEmpty(ff)) throw new Exception("未找到 ffmpeg");

        var psi = new ProcessStartInfo
        {
            FileName = ff,
            Arguments = $"-nostdin -hide_banner -loglevel error -y -i \"{input}\" " +
                        "-map_metadata -1 -map_chapters -1 -vn " +
                        "-c:a libvorbis -q:a 4 " +
                        "-fflags +bitexact -flags:a +bitexact " +
                        $"\"{output}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Process? proc = null;
        try
        {
            proc = Process.Start(psi) ?? throw new Exception("无法启动 ffmpeg");
            var so = proc.StandardOutput.ReadToEndAsync();
            var se = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(300_000))
            {
                try { proc.Kill(); } catch { }
                throw new Exception("ffmpeg 超时");
            }

            var err = "";
            try { err = se.GetAwaiter().GetResult(); } catch { }
            try { so.GetAwaiter().GetResult(); } catch { }

            if (proc.ExitCode != 0)
                throw new Exception($"ffmpeg 退出码 {proc.ExitCode}：{Truncate(err, 300)}");
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(3000); } } catch { }
                proc.Dispose();
            }
        }
    }

    private static void VerifyOggComplete(string oggPath)
    {
        if (!File.Exists(oggPath)) throw new Exception("OGG 未生成");

        FileStream? fs = null;
        for (int i = 0; i < 30; i++)
        {
            try { fs = new FileStream(oggPath, FileMode.Open, FileAccess.Read, FileShare.Read); break; }
            catch (IOException) { Thread.Sleep(500); }
        }
        if (fs == null) throw new Exception("OGG 仍被占用");

        try
        {
            if (fs.Length == 0) throw new Exception("OGG 为空");
            if (fs.Length < 4) throw new Exception("OGG 过小");

            long last = -1;
            int stable = 0;
            for (int i = 0; i < 20; i++)
            {
                var size = new FileInfo(oggPath).Length;
                if (size == last && size > 0) { if (++stable >= 2) break; }
                else { stable = 0; last = size; }
                Thread.Sleep(300);
            }

            fs.Position = 0;
            var h = new byte[4];
            var r = fs.Read(h, 0, 4);
            if (r < 4 || h[0] != (byte)'O' || h[1] != (byte)'g' || h[2] != (byte)'g' || h[3] != (byte)'S')
                throw new Exception("OGG 文件头无效");
        }
        finally { fs.Dispose(); }
    }

    private static void TryDelete(string path)
    {
        for (int i = 0; i < 5; i++)
        {
            try { if (File.Exists(path)) File.Delete(path); return; }
            catch { Thread.Sleep(200); }
        }
    }

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s.Substring(0, max) + "...");
}
