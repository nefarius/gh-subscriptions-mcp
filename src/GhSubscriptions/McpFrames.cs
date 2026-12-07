using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace GhSubscriptions;

public enum McpFraming
{
    Newline,
    ContentLength
}

public sealed class McpFrameReader
{
    private const int MaxMessageBytes = 8_000_000;
    private readonly ByteQueue _queue = new();
    private McpFraming? _framing;

    public McpFraming Framing => _framing ?? McpFraming.Newline;

    public async IAsyncEnumerable<string> ReadAllAsync(Stream input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var scratch = new byte[8192];
        while (true)
        {
            while (TryRead(out var message))
            {
                yield return message;
            }

            var read = await input.ReadAsync(scratch.AsMemory(), cancellationToken);
            if (read == 0)
            {
                yield break;
            }

            _queue.Append(scratch.AsSpan(0, read));
        }
    }

    public static void Write(Stream output, string json, McpFraming framing)
    {
        if (framing == McpFraming.Newline)
        {
            var line = json.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal) + "\n";
            var bytes = Encoding.UTF8.GetBytes(line);
            output.Write(bytes);
        }
        else
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
            output.Write(header);
            output.Write(bytes);
        }

        output.Flush();
    }

    private bool TryRead(out string message)
    {
        message = "";
        SkipPreamble();
        if (_queue.Count == 0 || IncompleteBom())
        {
            return false;
        }

        _framing ??= _queue.At(0) switch
        {
            (byte)'{' => McpFraming.Newline,
            (byte)'C' or (byte)'c' => McpFraming.ContentLength,
            _ => throw new InvalidDataException("Unrecognized MCP framing.")
        };

        if (_framing == McpFraming.Newline)
        {
            var span = _queue.Written;
            var newline = span.IndexOf((byte)'\n');
            if (newline < 0)
            {
                return false;
            }

            var line = Encoding.UTF8.GetString(span[..newline]).TrimEnd('\r').Trim();
            _queue.Discard(newline + 1);
            if (line.Length == 0)
            {
                return TryRead(out message);
            }

            message = line;
            return true;
        }

        var headerSpan = _queue.Written;
        var marker = headerSpan.IndexOf("\r\n\r\n"u8);
        if (marker < 0)
        {
            return false;
        }

        var length = ParseContentLength(Encoding.ASCII.GetString(headerSpan[..marker]));
        var total = marker + 4 + length;
        if (headerSpan.Length < total)
        {
            return false;
        }

        message = Encoding.UTF8.GetString(headerSpan.Slice(marker + 4, length));
        _queue.Discard(total);
        return true;
    }

    private void SkipPreamble()
    {
        if (_framing is not null)
        {
            return;
        }

        while (_queue.Count >= 3
            && _queue.At(0) == 0xEF
            && _queue.At(1) == 0xBB
            && _queue.At(2) == 0xBF)
        {
            _queue.Discard(3);
        }

        while (_queue.Count > 0 && _queue.At(0) is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            _queue.Discard(1);
        }
    }

    private bool IncompleteBom()
    {
        if (_framing is not null || _queue.Count is 0 or > 2 || _queue.At(0) != 0xEF)
        {
            return false;
        }

        return _queue.Count == 1 || _queue.At(1) == 0xBB;
    }

    private static int ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            if (!line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || length is < 0 or > MaxMessageBytes)
            {
                throw new InvalidDataException("Invalid Content-Length.");
            }

            return length;
        }

        throw new InvalidDataException("Missing Content-Length.");
    }

    private sealed class ByteQueue
    {
        private byte[] _buffer = new byte[8192];
        private int _start;
        private int _count;

        public int Count => _count;

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(_start, _count);

        public byte At(int index) => _buffer[_start + index];

        public void Append(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0)
            {
                return;
            }

            if (_start > 0 && _start + _count + data.Length > _buffer.Length)
            {
                _buffer.AsSpan(_start, _count).CopyTo(_buffer);
                _start = 0;
            }

            if (_start + _count + data.Length > _buffer.Length)
            {
                var grown = new byte[Math.Max(_buffer.Length * 2, _count + data.Length)];
                _buffer.AsSpan(_start, _count).CopyTo(grown);
                _buffer = grown;
                _start = 0;
            }

            data.CopyTo(_buffer.AsSpan(_start + _count));
            _count += data.Length;
        }

        public void Discard(int count)
        {
            _start += count;
            _count -= count;
            if (_count == 0)
            {
                _start = 0;
            }
        }
    }
}
