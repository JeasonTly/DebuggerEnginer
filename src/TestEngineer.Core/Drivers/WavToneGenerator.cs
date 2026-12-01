using System.Buffers.Binary;
using System.Text;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Drivers;

/// <summary>
/// 生成标准测试正弦波 PCM WAV，并按 RIFF/WAVE chunk 规范遍历校验录音文件、在独立副本上修复未回填的 chunk 长度（保留原件）。
/// </summary>
public static class WavToneGenerator
{
    /// <summary>生成 16-bit PCM 正弦波测试 WAV 字节数组（默认 5 秒、48kHz、双声道、1000Hz、-6dBFS 幅度防削顶）。</summary>
    public static byte[] GenerateSineWavePcm16(
        double frequencyHz = 1000.0,
        int durationSeconds = 5,
        int sampleRate = 48000,
        int channels = 2,
        double amplitude = 0.5)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(durationSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);

        var clampedAmp = Math.Clamp(amplitude, 0.05, 0.98);
        var totalFrames = sampleRate * durationSeconds;
        const int bitsPerSample = 16;
        var blockAlign = channels * (bitsPerSample / 8);
        var byteRate = sampleRate * blockAlign;
        var dataSize = totalFrames * blockAlign;
        var riffChunkSize = 36 + dataSize;

        var bytes = new byte[44 + dataSize];
        var span = bytes.AsSpan();

        Encoding.ASCII.GetBytes("RIFF", span[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)riffChunkSize);
        Encoding.ASCII.GetBytes("WAVE", span[8..12]);
        Encoding.ASCII.GetBytes("fmt ", span[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], 1); // PCM = 1
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], bitsPerSample);
        Encoding.ASCII.GetBytes("data", span[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)dataSize);

        var pos = 44;
        var twoPiF = 2.0 * Math.PI * frequencyHz;
        for (var i = 0; i < totalFrames; i++)
        {
            var sampleVal = (short)Math.Round(short.MaxValue * clampedAmp * Math.Sin(twoPiF * i / sampleRate));
            for (var ch = 0; ch < channels; ch++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(span.Slice(pos, 2), sampleVal);
                pos += 2;
            }
        }

        return bytes;
    }

    /// <summary>
    /// 按 RIFF/WAVE chunk 结构逐块扫描（支持 fmt 后存在 JUNK / LIST / fact 等附加块），
    /// 判断文件头是否完整、是否存在 tinycap 未回填的 0 长度头、是否存在尾帧截断。
    /// </summary>
    public static WavInspectionResult InspectFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return Invalid("文件不存在。");
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return InspectStream(fs);
    }

    public static WavInspectionResult InspectStream(Stream stream)
    {
        if (stream.Length < 44)
        {
            return Invalid($"文件过小（{stream.Length} 字节 < 44 字节最小 WAV 头）。");
        }

        stream.Position = 0;
        Span<byte> riffHeader = stackalloc byte[12];
        stream.ReadExactly(riffHeader);
        if (!riffHeader[..4].SequenceEqual("RIFF"u8) || !riffHeader[8..12].SequenceEqual("WAVE"u8))
        {
            return Invalid("非 RIFF/WAVE 容器头。");
        }

        var declaredRiffSize = BinaryPrimitives.ReadUInt32LittleEndian(riffHeader[4..8]);

        var foundFmt = false;
        ushort audioFormat = 0, channels = 0, bitsPerSample = 0, blockAlign = 0;
        uint sampleRate = 0;

        var foundData = false;
        var dataHeaderOffset = -1;
        uint declaredDataSize = 0;
        long actualDataBytes = 0;
        var hasExtraAfterData = false;

        Span<byte> chunkHead = stackalloc byte[8];
        Span<byte> fmtBuf = stackalloc byte[16];
        while (stream.Position + 8 <= stream.Length)
        {
            var chunkStart = stream.Position;
            stream.ReadExactly(chunkHead);
            var id = Encoding.ASCII.GetString(chunkHead[..4]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHead[4..8]);
            var payloadStart = stream.Position;

            if (id == "fmt ")
            {
                if (size < 16 || payloadStart + size > stream.Length)
                {
                    return Invalid("fmt 块损坏或超出文件末尾。");
                }

                stream.ReadExactly(fmtBuf);
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf[..2]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf[2..4]);
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuf[4..8]);
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf[12..14]);
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf[14..16]);
                if (blockAlign == 0 && channels > 0 && bitsPerSample >= 8)
                {
                    blockAlign = (ushort)(channels * (bitsPerSample / 8));
                }

                foundFmt = true;
                var padded = size + (size & 1);
                stream.Position = Math.Min(stream.Length, payloadStart + padded);
                continue;
            }

            if (id == "data")
            {
                foundData = true;
                dataHeaderOffset = (int)chunkStart;
                declaredDataSize = size;
                var remaining = stream.Length - payloadStart;

                if (size == 0 && remaining > 0)
                {
                    // 典型 tinycap 未回填头：data 块位于末尾，剩余全部为 PCM 采样
                    actualDataBytes = remaining;
                }
                else if (size > remaining)
                {
                    // 声明长度大于实际落盘字节（录音中途断电/断连截断）
                    actualDataBytes = remaining;
                }
                else
                {
                    actualDataBytes = size;
                    var afterData = payloadStart + size + (size & 1);
                    if (afterData + 8 <= stream.Length)
                    {
                        hasExtraAfterData = true;
                    }
                }

                break;
            }

            // 其他已知辅助块（JUNK, LIST, fact, bext 等）：按偶数字节对齐跳过
            if (!IsPlausibleFourCc(chunkHead[..4]))
            {
                return Invalid($"在偏移 {chunkStart} 遇到非法 chunk 标识，无法确定后续布局。");
            }

            var step = (long)size + (size & 1);
            if (step <= 0 && size != 0 || payloadStart + step > stream.Length)
            {
                return Invalid($"辅助块 {id} 长度（{size}）超出文件边界。");
            }

            stream.Position = payloadStart + step;
        }

        if (!foundFmt || !foundData || dataHeaderOffset < 0)
        {
            return Invalid("缺少必需的 fmt 或 data 块。");
        }

        if (blockAlign == 0)
        {
            return Invalid("帧对齐字节数（blockAlign）为 0，格式异常。");
        }

        var hasTruncatedFrame = actualDataBytes % blockAlign != 0;
        var expectedRiff = stream.Length - 8;
        var riffUnfilled = declaredRiffSize is 0 or 36 && stream.Length > 44;
        var dataMismatch = declaredDataSize != actualDataBytes;
        var needsRepair = riffUnfilled || dataMismatch || hasTruncatedFrame;

        // 仅当 data 是文件最后一个块（无未知后续块）且具备有效采样数据时，才能 100% 确定性地算出修复长度
        var alignedActualData = actualDataBytes - (actualDataBytes % blockAlign);
        var canRepair = needsRepair
                        && !hasExtraAfterData
                        && alignedActualData > 0
                        && stream.Length - 8 <= uint.MaxValue;

        string diag;
        if (!needsRepair)
        {
            var sec = sampleRate > 0 ? alignedActualData / (double)(sampleRate * blockAlign) : 0;
            diag = actualDataBytes == 0
                ? "WAV 头完整，但音频采样数据为 0 字节。"
                : $"WAV 结构正常：{sampleRate}Hz · {channels}ch · {bitsPerSample}bit · 约 {sec:0.00}s（{actualDataBytes} 字节）。";
        }
        else if (canRepair)
        {
            diag = $"检测到 WAV 长度未回填或尾帧截断（声明 data={declaredDataSize}，有效帧字节={alignedActualData}）；可生成修复副本并保留原件。";
        }
        else
        {
            diag = hasExtraAfterData
                ? "data 块后存在附加 chunk 且长度不一致，不做猜测修复，已保留原件。"
                : "录音文件无有效完整采样帧，保留原件供诊断。";
        }

        return new WavInspectionResult(
            IsValidRiffWave: true,
            AudioFormat: audioFormat,
            Channels: channels,
            SampleRate: sampleRate,
            BitsPerSample: bitsPerSample,
            BlockAlign: blockAlign,
            DeclaredDataBytes: declaredDataSize,
            ActualAvailableDataBytes: actualDataBytes,
            DataChunkOffset: dataHeaderOffset,
            HasExtraChunksAfterData: hasExtraAfterData,
            HasTruncatedFrame: hasTruncatedFrame,
            NeedsHeaderRepair: needsRepair,
            CanDeterministicallyRepair: canRepair,
            DiagnosticMessage: diag);
    }

    /// <summary>
    /// 检验录音文件；若需要且可以确定性修复，则在同目录生成 <c>*-repaired.wav</c> 副本并修正 RIFF/data 长度与完整帧边界，绝不覆写原件。
    /// </summary>
    public static (WavInspectionResult Inspection, string? RepairedCopyPath) InspectAndCreateRepairedCopyIfNeeded(string originalPath)
    {
        var info = InspectFile(originalPath);
        if (!info.NeedsHeaderRepair || !info.CanDeterministicallyRepair)
        {
            return (info, null);
        }

        var dir = Path.GetDirectoryName(originalPath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(originalPath);
        var ext = Path.GetExtension(originalPath);
        var repairedPath = Path.Combine(dir, $"{stem}-repaired{ext}");

        var alignedDataBytes = info.ActualAvailableDataBytes - (info.ActualAvailableDataBytes % info.BlockAlign);
        var totalCopyBytes = (long)info.DataChunkOffset + 8 + alignedDataBytes;
        var riffSize = (uint)(totalCopyBytes - 8);
        var dataSize = (uint)alignedDataBytes;

        using (var src = new FileStream(originalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = new FileStream(repairedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var buf = new byte[65536];
            var remaining = totalCopyBytes;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buf.Length, remaining);
                var read = src.Read(buf, 0, toRead);
                if (read <= 0) break;
                dst.Write(buf, 0, read);
                remaining -= read;
            }

            Span<byte> u32 = stackalloc byte[4];
            dst.Position = 4;
            BinaryPrimitives.WriteUInt32LittleEndian(u32, riffSize);
            dst.Write(u32);

            dst.Position = info.DataChunkOffset + 4;
            BinaryPrimitives.WriteUInt32LittleEndian(u32, dataSize);
            dst.Write(u32);
        }

        return (info, repairedPath);
    }

    private static bool IsPlausibleFourCc(ReadOnlySpan<byte> id)
    {
        foreach (var b in id)
        {
            if (b < 0x20 || b > 0x7E) return false;
        }

        return true;
    }

    private static WavInspectionResult Invalid(string reason) => new(
        IsValidRiffWave: false,
        AudioFormat: 0,
        Channels: 0,
        SampleRate: 0,
        BitsPerSample: 0,
        BlockAlign: 0,
        DeclaredDataBytes: 0,
        ActualAvailableDataBytes: 0,
        DataChunkOffset: -1,
        HasExtraChunksAfterData: false,
        HasTruncatedFrame: false,
        NeedsHeaderRepair: false,
        CanDeterministicallyRepair: false,
        DiagnosticMessage: reason);
}
