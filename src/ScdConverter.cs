using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MogPlaylistHelper;

/// <summary>
/// FFXIV SCD 封装（OGG Vorbis）。
/// 实现移植自 VFXEditor（0ceal0t/Dalamud-VFXEditor）的 ScdFile / ScdAudioEntry / ScdVorbis。
///
/// SCD 布局（来自 ScdFile.Write）：
///   [0x00] SEDBSSCF 头 48 字节
///          +0x08 SedbVersion, +0x0E HeaderSize(=0x30), +0x10 FileSize
///   [0x30] 计数与偏移字段
///          +0x00 short soundCount, +0x02 short trackCount, +0x04 short audioCount, +0x06 short unknown
///          +0x08 int trackOffset, +0x0C int audioOffset, +0x10 int layoutOffset,
///          +0x14 int routingOffset, +0x18 int attributeOffset, +0x1C int eofPaddingSize
///   [0x50] 各偏移表（每张表后 16 字节对齐）
///   之后依次：layouts → sounds → tracks → attributes → **audio 条目（在最后）**
///
/// 音频条目（ScdAudioEntry）：
///   +0x00 DataLength, +0x04 NumChannels, +0x08 SampleRate, +0x0C Format(6=Vorbis),
///   +0x10 LoopStart, +0x14 LoopEnd, +0x18 SubInfoSize, +0x1C Flags      ← 共 32 字节
///   随后是 Vorbis 子信息（ScdVorbis）：
///   +0x00 short EncodeMode, +0x02 short EncodeByte, +0x04 int XorOffset, +0x08 int XorSize,
///   +0x0C float SeekStep, +0x10 int SeekTableSize, +0x14 int VorbisHeaderSize,
///   +0x18 int Unknown1, +0x1C int Unknown2, 然后 seek 表，然后 OGG 数据
///
/// **seek 表不是页偏移列表**，而是「每 SeekStep(0.1) 秒一个采样点，对应的字节偏移」。
/// </summary>
public static class ScdConverter
{
    private const int AudioFormatVorbis = 0x06;
    private const float DefaultSeekStep = 0.1f;

    // "OggS" + version 0
    private static readonly byte[] PagePattern = { 0x4F, 0x67, 0x67, 0x53, 0x00 };

    public static void GenerateScd(string oggPath, string scdPath, string templatePath, bool forceLoop = false)
    {
        var ogg = File.ReadAllBytes(oggPath);
        if (ogg.Length < 27 || !IsOggAt(ogg, 0))
            throw new Exception("输入文件不是有效的 OGG（找不到 OggS 文件头）");

        var tpl = File.ReadAllBytes(templatePath);
        if (tpl.Length < 0x50 || System.Text.Encoding.ASCII.GetString(tpl, 0, 8) != "SEDBSSCF")
            throw new Exception($"模板不是有效的 SCD 文件: {templatePath}");

        int headerSize = BitConverter.ToUInt16(tpl, 0x0E);
        int audioTabOff = BitConverter.ToInt32(tpl, headerSize + 0x0C);
        if (audioTabOff <= 0 || audioTabOff + 4 > tpl.Length)
            throw new Exception("模板 audioOffset 字段异常");

        int audioEntryOff = BitConverter.ToInt32(tpl, audioTabOff);
        if (audioEntryOff <= 0 || audioEntryOff + 32 > tpl.Length)
            throw new Exception("模板音频条目位置异常");

        // 沿用模板的 Flags，保留原有音频行为（Marker 等）
        int flags = BitConverter.ToInt32(tpl, audioEntryOff + 0x1C);

        // 循环策略：forceLoop 时整首循环；否则沿用模板（LoopEnd==0 表示不循环）
        int tplLoopEnd = BitConverter.ToInt32(tpl, audioEntryOff + 0x14);
        bool loop = forceLoop || tplLoopEnd != 0;

        var (channels, sampleRate) = ReadVorbisInfo(ogg);
        if (channels <= 0 || sampleRate <= 0)
            throw new Exception("无法从 OGG 里读取声道数/采样率");

        var seekTable = BuildSeekTable(ogg, sampleRate, DefaultSeekStep, out var finalSeekStep);

        // ---- 构造新的音频条目 ----
        int subInfoSize = 0x20 + seekTable.Count * 4; // VorbisHeaderSize = 0

        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            w.Write(ogg.Length);      // DataLength
            w.Write(channels);        // NumChannels
            w.Write(sampleRate);      // SampleRate
            w.Write(AudioFormatVorbis);
            w.Write(0);               // LoopStart
            w.Write(loop ? ogg.Length : 0); // LoopEnd（整首循环 / 不循环）
            w.Write(subInfoSize);
            w.Write(flags);

            // Vorbis 子信息（未加密）
            w.Write((short)0);        // EncodeMode
            w.Write((short)0);        // EncodeByte
            w.Write(0);               // XorOffset
            w.Write(0);               // XorSize
            w.Write(finalSeekStep);   // SeekStep（算法动态调整后的值）
            w.Write(seekTable.Count * 4);
            w.Write(0);               // VorbisHeaderSize
            w.Write(0);               // Unknown1
            w.Write(0);               // Unknown2
            foreach (var s in seekTable) w.Write(s);
            w.Write(ogg);             // DecodedData
            w.Flush();
        }

        var entry = ms.ToArray();

        // 音频条目在文件末尾，前面的结构原样保留即可
        int rawLen = audioEntryOff + entry.Length;
        int padded = (rawLen + 15) / 16 * 16;

        var outBuf = new byte[padded];
        Array.Copy(tpl, 0, outBuf, 0, audioEntryOff);
        Array.Copy(entry, 0, outBuf, audioEntryOff, entry.Length);

        // 总长度
        WriteU32(outBuf, 0x10, (uint)padded);

        File.WriteAllBytes(scdPath, outBuf);

        // ---- 自检 ----
        var check = File.ReadAllBytes(scdPath);
        int hs2 = BitConverter.ToUInt16(check, 0x0E);
        int aTab2 = BitConverter.ToInt32(check, hs2 + 0x0C);
        int aEntry2 = BitConverter.ToInt32(check, aTab2);
        int dLen = BitConverter.ToInt32(check, aEntry2 + 0x00);
        int fmt = BitConverter.ToInt32(check, aEntry2 + 0x0C);

        if (BitConverter.ToInt32(check, 0x10) != check.Length) throw new Exception("自检失败：fileSize 不符");
        if (dLen != ogg.Length) throw new Exception("自检失败：DataLength 不符");
        if (fmt != AudioFormatVorbis) throw new Exception("自检失败：Format 不符");
        if (aEntry2 + 32 + subInfoSize + ogg.Length > check.Length) throw new Exception("自检失败：条目越界");
    }

    /// <summary>
    /// 判断模板是不是「音乐」类型（声音条目带 Music 标志位 0x0020）。
    /// 音乐才需要整首循环；音效通常是一次性播放。
    /// </summary>
    public static bool IsMusicTemplate(string scdPath)
    {
        try
        {
            var b = File.ReadAllBytes(scdPath);
            if (b.Length < 0x60 || System.Text.Encoding.ASCII.GetString(b, 0, 8) != "SEDBSSCF") return false;

            int hs = BitConverter.ToUInt16(b, 0x0E);
            int soundTab = hs + 32;                       // 第一张偏移表就是 sound
            if (soundTab + 4 > b.Length) return false;

            int soundEntry = BitConverter.ToInt32(b, soundTab);
            if (soundEntry <= 0 || soundEntry + 6 > b.Length) return false;

            ushort attr = BitConverter.ToUInt16(b, soundEntry + 4);
            return (attr & 0x0020) != 0;                 // SoundAttribute.Music
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取 SCD 里的音频格式（0x06=Vorbis, 0x0C=MS-ADPCM, 0x01=PCM …）</summary>
    public static int GetFormat(string scdPath)
    {
        var b = File.ReadAllBytes(scdPath);
        if (b.Length < 0x60 || System.Text.Encoding.ASCII.GetString(b, 0, 8) != "SEDBSSCF")
            throw new Exception("不是有效的 SCD 文件");

        int headerSize = BitConverter.ToUInt16(b, 0x0E);
        int audioTabOff = BitConverter.ToInt32(b, headerSize + 0x0C);
        int entry = BitConverter.ToInt32(b, audioTabOff);
        if (entry <= 0 || entry + 32 > b.Length) throw new Exception("音频条目异常");
        return BitConverter.ToInt32(b, entry + 0x0C);
    }

    public static string FormatName(int fmt) => fmt switch
    {
        0x01 => "PCM",
        0x05 => "ATRAC3",
        0x06 => "OGG Vorbis",
        0x0B => "XMA",
        0x0C => "MS-ADPCM",
        0x0D => "ATRAC3+",
        0x1A => "HCA",
        _ => $"未知(0x{fmt:X})"
    };

    /// <summary>
    /// 把 SCD 里 PCM / MS-ADPCM 的音频连同 WAVEFORMATEX 一起包成标准 WAV，
    /// 这样交给 ffmpeg 或 NAudio 都能直接识别。
    /// </summary>
    public static byte[] BuildWav(string scdPath)
    {
        var b = File.ReadAllBytes(scdPath);
        if (b.Length < 0x60 || System.Text.Encoding.ASCII.GetString(b, 0, 8) != "SEDBSSCF")
            throw new Exception("不是有效的 SCD 文件");

        int headerSize = BitConverter.ToUInt16(b, 0x0E);
        int audioTabOff = BitConverter.ToInt32(b, headerSize + 0x0C);
        int entry = BitConverter.ToInt32(b, audioTabOff);
        if (entry <= 0 || entry + 32 > b.Length) throw new Exception("音频条目异常");

        int dataLen = BitConverter.ToInt32(b, entry + 0x00);
        int fmt = BitConverter.ToInt32(b, entry + 0x0C);
        int subInfo = BitConverter.ToInt32(b, entry + 0x18);

        if (fmt != 0x01 && fmt != 0x0C)
            throw new Exception($"不支持把 {FormatName(fmt)} 转成 WAV");
        if (dataLen <= 0 || subInfo <= 0) throw new Exception("音频长度/格式信息异常");

        int subStart = entry + 32;
        int dataStart = subStart + subInfo;
        if (subStart + subInfo > b.Length || dataStart + dataLen > b.Length)
            throw new Exception("数据区越界");

        int fmtPad = subInfo % 2;
        int dataPad = dataLen % 2;
        int riffSize = 4 + (8 + subInfo + fmtPad) + (8 + dataLen + dataPad);

        using var ms = new MemoryStream(8 + riffSize);
        using var w = new BinaryWriter(ms);

        w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        w.Write(riffSize);
        w.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));

        w.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        w.Write(subInfo);
        w.Write(b, subStart, subInfo);
        for (int i = 0; i < fmtPad; i++) w.Write((byte)0);

        w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        w.Write(dataLen);
        w.Write(b, dataStart, dataLen);
        for (int i = 0; i < dataPad; i++) w.Write((byte)0);

        w.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// 从 SCD 里抽出音频数据（仅 Vorbis）。
    /// </summary>
    public static byte[] ExtractOgg(string scdPath)
    {
        var b = File.ReadAllBytes(scdPath);
        if (b.Length < 0x50 || System.Text.Encoding.ASCII.GetString(b, 0, 8) != "SEDBSSCF")
            throw new Exception("不是有效的 SCD 文件");

        int headerSize = BitConverter.ToUInt16(b, 0x0E);
        int audioTabOff = BitConverter.ToInt32(b, headerSize + 0x0C);
        if (audioTabOff <= 0 || audioTabOff + 4 > b.Length) throw new Exception("audioOffset 异常");

        int entry = BitConverter.ToInt32(b, audioTabOff);
        if (entry <= 0 || entry + 32 > b.Length) throw new Exception("音频条目异常");

        int dataLen = BitConverter.ToInt32(b, entry + 0x00);
        int format = BitConverter.ToInt32(b, entry + 0x0C);
        if (format != AudioFormatVorbis)
            throw new Exception($"该音频不是 OGG（实际是 {FormatName(format)}）");
        if (dataLen <= 0 || dataLen > b.Length) throw new Exception("音频长度异常");

        int sub = entry + 32;
        if (sub + 32 > b.Length) throw new Exception("子信息越界");

        short encodeMode = BitConverter.ToInt16(b, sub + 0x00);
        if (encodeMode != 0) throw new Exception("该 SCD 音频已加密，无法试听");

        int seekBytes = BitConverter.ToInt32(b, sub + 0x10);
        int vorbisHdrSize = BitConverter.ToInt32(b, sub + 0x14);
        int dataOff = sub + 0x20 + seekBytes + vorbisHdrSize;

        if (dataOff + dataLen > b.Length) throw new Exception("数据区越界");

        var ogg = new byte[dataLen];
        Array.Copy(b, dataOff, ogg, 0, dataLen);
        return ogg;
    }

    /// <summary>
    /// 构建 seek 表：每 SeekStep 秒一个采样点，记录对应 OGG 页的字节偏移。
    /// 逐行对应 VFXEditor 的 ScdVorbis.PopulateSeekTable。
    /// </summary>
    private static List<int> BuildSeekTable(byte[] ogg, int sampleRate, float seekStep, out float finalSeekStep)
    {
        var table = new List<int>();
        int i = 0;

        while (i < ogg.Length - 27)
        {
            if (!IsPagePatternAt(ogg, i))
            {
                i++;
                continue;
            }

            int pos = i; // VorbisHeaderSize 为 0，所以 pos = 页偏移
            long granule = BitConverter.ToInt32(ogg, i + 6);
            if (granule < 0) granule = 0;
            float maxTime = (float)granule / sampleRate;

            if (table.Count == 1 && maxTime > seekStep)
                seekStep = maxTime;

            // 填满中间所有桶，保证索引与真实时间同步
            int guard = 0;
            while ((seekStep * table.Count) - maxTime < 0.02f)
            {
                table.Add(pos);
                if (++guard > 1_000_000) break;
            }

            int segs = ogg[i + 26];
            if (i + 27 + segs > ogg.Length) break;
            int body = 0;
            for (int s = 0; s < segs; s++) body += ogg[i + 27 + s];
            int next = i + 27 + segs + body;
            i = next > i ? next : i + 1;
        }

        finalSeekStep = seekStep;
        return table;
    }

    /// <summary>从 OGG 的 Vorbis 识别头读取声道数与采样率</summary>
    private static (int channels, int sampleRate) ReadVorbisInfo(byte[] ogg)
    {
        int i = 0;
        while (i < ogg.Length - 27)
        {
            if (!IsOggAt(ogg, i)) { i++; continue; }

            int segs = ogg[i + 26];
            if (i + 27 + segs > ogg.Length) break;
            int payload = i + 27 + segs;

            if (payload + 16 <= ogg.Length &&
                ogg[payload] == 0x01 &&
                System.Text.Encoding.ASCII.GetString(ogg, payload + 1, 6) == "vorbis")
            {
                int ch = ogg[payload + 11];
                int rate = BitConverter.ToInt32(ogg, payload + 12);
                return (ch, rate);
            }

            int body = 0;
            for (int s = 0; s < segs; s++) body += ogg[i + 27 + s];
            int next = i + 27 + segs + body;
            i = next > i ? next : i + 1;
        }
        return (0, 0);
    }

    private static bool IsPagePatternAt(byte[] b, int off)
    {
        if (off < 0 || off + PagePattern.Length > b.Length) return false;
        for (int k = 0; k < PagePattern.Length; k++)
            if (b[off + k] != PagePattern[k]) return false;
        return true;
    }

    private static bool IsOggAt(byte[] b, int off)
        => off >= 0 && off + 4 <= b.Length &&
           b[off] == (byte)'O' && b[off + 1] == (byte)'g' &&
           b[off + 2] == (byte)'g' && b[off + 3] == (byte)'S';

    private static void WriteU32(byte[] b, int off, uint v)
    {
        b[off] = (byte)(v & 0xFF);
        b[off + 1] = (byte)((v >> 8) & 0xFF);
        b[off + 2] = (byte)((v >> 16) & 0xFF);
        b[off + 3] = (byte)((v >> 24) & 0xFF);
    }
}

public static class MetaJsonUpdater
{
    public static void AddSongOption(string metaPath, string playlistName, string songName, string scdRelativePath)
    {
        var raw = File.ReadAllBytes(metaPath);
        var json = DecodeMeta(raw, out var encoding);

        var node = JsonNode.Parse(json, null, new JsonDocumentOptions { AllowTrailingCommas = true })
                   ?? throw new Exception("meta.json 解析结果为空");

        var groupsNode = node["Groups"] ?? throw new Exception("meta.json 缺少 Groups 字段");
        var groups = groupsNode.AsArray();

        JsonObject? targetGroup = null;
        foreach (var g in groups)
        {
            if (g?["Name"]?.GetValue<string>() == playlistName)
            {
                targetGroup = g.AsObject();
                break;
            }
        }

        if (targetGroup == null)
            throw new Exception($"meta.json 里找不到分组「{playlistName}」");

        var optionsNode = targetGroup["Options"] ?? throw new Exception($"分组「{playlistName}」缺少 Options 字段");
        var options = optionsNode.AsArray();

        var exists = false;
        foreach (var o in options)
            if (o?["Name"]?.GetValue<string>() == songName) { exists = true; break; }

        if (!exists)
        {
            options.Add(new JsonObject
            {
                ["Id"] = Guid.NewGuid().ToString(),
                ["Name"] = songName,
                ["Files"] = new JsonObject
                {
                    ["sound/guitar.scd"] = scdRelativePath
                }
            });
        }

        var writeOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var output = node.ToJsonString(writeOptions);

        WriteWithRetry(metaPath, output, encoding);
    }

    private static string DecodeMeta(byte[] raw, out System.Text.Encoding encoding)
    {
        var utf8Strict = new System.Text.UTF8Encoding(false, true);
        string text;
        try
        {
            text = utf8Strict.GetString(raw);
            encoding = new System.Text.UTF8Encoding(false);
        }
        catch (System.Text.DecoderFallbackException)
        {
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                var gbk = System.Text.Encoding.GetEncoding(936);
                text = gbk.GetString(raw);
                encoding = gbk;
            }
            catch
            {
                text = System.Text.Encoding.UTF8.GetString(raw);
                encoding = new System.Text.UTF8Encoding(false);
            }
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text.Substring(1);
        return text;
    }

    private static void WriteWithRetry(string path, string content, System.Text.Encoding encoding)
    {
        for (int i = 0; i < 10; i++)
        {
            try
            {
                File.WriteAllText(path, content, encoding);
                return;
            }
            catch (IOException)
            {
                System.Threading.Thread.Sleep(300);
            }
        }
        File.WriteAllText(path, content, encoding);
    }
}