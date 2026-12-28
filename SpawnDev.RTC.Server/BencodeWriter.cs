using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace SpawnDev.RTC.Server;

/// <summary>
/// Writes bencoded data (BEP 3) into a buffer. The caller writes the keys of a dictionary in ascending byte order, as BEP 3 asks.
/// </summary>
internal readonly struct BencodeWriter(IBufferWriter<byte> output)
{
    public void BeginDictionary() => Byte((byte)'d');
    public void BeginList() => Byte((byte)'l');
    public void End() => Byte((byte)'e');

    public void Integer(long value)
    {
        Byte((byte)'i');
        Number(value);
        Byte((byte)'e');
    }

    public void Bytes(ReadOnlySpan<byte> value)
    {
        Number(value.Length);
        Byte((byte)':');
        output.Write(value);
    }

    public void Text(string value) => Bytes(Encoding.UTF8.GetBytes(value));

    /// <summary>A string that holds one byte per char, such as an info hash.</summary>
    public void Binary(string value) => Bytes(Encoding.Latin1.GetBytes(value));

    private void Number(long value)
    {
        Utf8Formatter.TryFormat(value, output.GetSpan(20), out var written);
        output.Advance(written);
    }

    private void Byte(byte value)
    {
        output.GetSpan(1)[0] = value;
        output.Advance(1);
    }
}
