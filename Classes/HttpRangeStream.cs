using System.Net;
using System.Net.Http.Headers;

namespace reactivo.Classes;

/// <summary>
/// Seekable read-only view of a remote file that downloads only the blocks the decoder touches,
/// so jumping ahead in a track does not fetch what was skipped.
/// </summary>
internal sealed class HttpRangeStream : Stream
{
    private const int BlockSize = 256 * 1024;

    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly long _maxLength;
    private readonly Dictionary<long, byte[]> _blocks = new();
    private long _position;

    public HttpRangeStream(HttpClient http, Uri url, long maxLength)
    {
        _http = http;
        _url = url;
        _maxLength = maxLength;
        GetBlock(0);
    }

    public override long Length => _length;
    private long _length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Max(0, value);
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    public override int Read(byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (count > 0 && _position < _length)
        {
            byte[] block = GetBlock(_position / BlockSize);
            int inBlock = (int)(_position % BlockSize);
            int take = Math.Min(count, block.Length - inBlock);
            if (take <= 0) break;
            Array.Copy(block, inBlock, buffer, offset, take);
            offset += take;
            count -= take;
            total += take;
            _position += take;
        }
        return total;
    }

    private byte[] GetBlock(long index)
    {
        if (_blocks.TryGetValue(index, out byte[]? cached)) return cached;

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return Download(index);
            }
            catch (HttpRequestException) when (attempt == 0)
            {
                Thread.Sleep(200);
            }
        }
    }

    private byte[] Download(long index)
    {
        long start = index * BlockSize;
        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.Range = new RangeHeaderValue(start, start + BlockSize - 1);
        using HttpResponseMessage response = _http.Send(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        bool partial = response.StatusCode == HttpStatusCode.PartialContent;
        long total = (partial ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength)
            ?? throw new InvalidDataException("Stream length is unknown.");
        if (total > _maxLength) throw new InvalidDataException("Stream is too large.");
        _length = total;

        using Stream body = response.Content.ReadAsStream();
        if (partial)
        {
            return _blocks[index] = ReadBlock(body, Math.Min(BlockSize, total - start));
        }

        // The server ignored the range and is sending the whole file: keep all of it
        for (long i = 0; i * BlockSize < total; i++)
        {
            _blocks[i] = ReadBlock(body, Math.Min(BlockSize, total - i * BlockSize));
        }
        return _blocks[index];
    }

    private static byte[] ReadBlock(Stream body, long size)
    {
        var block = new byte[size];
        body.ReadExactly(block);
        return block;
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => _length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
