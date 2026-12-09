using System.Globalization;
using System.Text;

namespace TestEngineer.Adb.DeviceTests;

public sealed record DeviceTestSlice(long RemoteSize, byte[] Payload, long NewOffset, bool Truncated);

public sealed record DeviceTestPullResponse(long RemoteSize, long Emitted, string Flag, byte[] Payload)
{
    public bool IsError => Flag is "bad_offset" or "error";
}

/// <summary>
/// 增量拉取的字节切片。偏移量是手机文件的字节位置。
/// 不完整的末行留到下次；文件变短时从 0 重新取，并标记截断。
/// </summary>
public static class DeviceTestPullCodec
{
    public const int MaxChunk = 262144;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static DeviceTestSlice Slice(ReadOnlySpan<byte> file, long offset, int maxChunk = MaxChunk)
    {
        if (offset < 0)
        {
            offset = 0;
        }

        if (maxChunk < 1)
        {
            maxChunk = MaxChunk;
        }

        var truncated = offset > file.Length;
        var start = truncated ? 0 : (int)Math.Min(offset, file.Length);
        var available = file.Length - start;
        var take = (int)Math.Min(available, maxChunk);
        var window = file.Slice(start, take).ToArray();
        var complete = TakeComplete(window);
        return new DeviceTestSlice(file.Length, complete, start + complete.Length, truncated);
    }

    public static string Format(DeviceTestSlice slice)
    {
        var flag = slice.Truncated ? "truncated" : "ok";
        var emitted = slice.Truncated ? slice.Payload.Length : slice.Payload.Length;
        return Format(slice.RemoteSize, emitted, flag, slice.Payload);
    }

    public static string Format(long remoteSize, long emitted, string flag, ReadOnlySpan<byte> payload)
    {
        var sb = new StringBuilder();
        sb.Append("TE_PULL ").Append(remoteSize.ToString(Inv)).Append(' ')
            .Append(emitted.ToString(Inv)).Append(' ').Append(flag).Append('\n');
        if (!payload.IsEmpty)
        {
            sb.Append(Convert.ToHexString(payload).ToLowerInvariant()).Append('\n');
        }

        return sb.ToString();
    }

    public static bool TryParse(string? stdout, out DeviceTestPullResponse response)
    {
        response = new DeviceTestPullResponse(0, 0, "error", []);
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        var lines = stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var header = lines.FirstOrDefault(line => line.StartsWith("TE_PULL ", StringComparison.Ordinal));
        if (header is null)
        {
            return false;
        }

        var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4
            || !long.TryParse(parts[1], NumberStyles.Integer, Inv, out var size)
            || !long.TryParse(parts[2], NumberStyles.Integer, Inv, out var emitted))
        {
            return false;
        }

        var flag = parts[3];
        if (emitted == 0)
        {
            response = new DeviceTestPullResponse(size, 0, flag, []);
            return true;
        }

        var hex = lines.FirstOrDefault(line => line.Length > 0 && !line.StartsWith("TE_PULL ", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        byte[] payload;
        try
        {
            payload = Convert.FromHexString(hex.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        if (payload.Length != emitted)
        {
            return false;
        }

        response = new DeviceTestPullResponse(size, emitted, flag, payload);
        return true;
    }

    public static long Advance(long previousOffset, DeviceTestPullResponse response) =>
        response.Flag == "truncated" ? response.Emitted : previousOffset + response.Emitted;

    private static byte[] TakeComplete(byte[] window)
    {
        if (window.Length == 0 || window[^1] == (byte)'\n')
        {
            return window;
        }

        var i = window.Length - 1;
        while (i >= 0 && window[i] != (byte)'\n')
        {
            i--;
        }

        return i < 0 ? [] : window[..(i + 1)];
    }
}
