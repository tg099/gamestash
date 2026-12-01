using System.Buffers.Binary;
using System.Text;

namespace Gamestash.Ubisoft;

/// <summary>
/// Just enough Protocol Buffers for Ubisoft's services: varints, strings, bytes and nested messages.
/// Ubisoft doesn't publish its schemas; the field numbers in this folder follow the community's dumps
/// (UplayDB/Protobufs).
/// </summary>
internal sealed class ProtoWriter
{
    private readonly MemoryStream _ms = new();

    private void Varint(ulong v)
    {
        while (v >= 0x80)
        {
            _ms.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }
        _ms.WriteByte((byte)v);
    }

    private void Tag(int field, int wire) => Varint((ulong)((field << 3) | wire));

    public ProtoWriter UInt(int field, ulong value)
    {
        Tag(field, 0);
        Varint(value);
        return this;
    }

    public ProtoWriter Bool(int field, bool value) => UInt(field, value ? 1UL : 0UL);

    public ProtoWriter String(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    public ProtoWriter Bytes(int field, ReadOnlySpan<byte> value)
    {
        Tag(field, 2);
        Varint((ulong)value.Length);
        _ms.Write(value);
        return this;
    }

    public ProtoWriter Message(int field, ProtoWriter inner) => Bytes(field, inner.ToArray());

    public byte[] ToArray() => _ms.ToArray();

    /// <summary>The message with a 4-byte big-endian length in front, as Ubisoft frames them.</summary>
    public byte[] Framed() => Frame(ToArray());

    public static byte[] Frame(ReadOnlySpan<byte> message)
    {
        var buf = new byte[4 + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)message.Length);
        message.CopyTo(buf.AsSpan(4));
        return buf;
    }
}

/// <summary>One field as read: a number for varints, the bytes for everything length-delimited.</summary>
internal readonly record struct ProtoField(int Number, int Wire, ulong Value, ReadOnlyMemory<byte> Data)
{
    public string Text => Encoding.UTF8.GetString(Data.Span);
    public ProtoMessage Message => new(Data);
}

/// <summary>A message to read fields from. Unknown fields are skipped; a later field of the same number wins.</summary>
internal readonly struct ProtoMessage(ReadOnlyMemory<byte> data)
{
    public ReadOnlyMemory<byte> Data => data;

    public IEnumerable<ProtoField> Fields()
    {
        var pos = 0;
        while (pos < data.Length)
        {
            var tag = ReadVarint(data.Span, ref pos);
            var number = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    yield return new ProtoField(number, wire, ReadVarint(data.Span, ref pos), default);
                    break;
                case 1:
                    Need(pos, 8);
                    yield return new ProtoField(number, wire, BinaryPrimitives.ReadUInt64LittleEndian(data.Span[pos..]), default);
                    pos += 8;
                    break;
                case 2:
                    var len = ReadVarint(data.Span, ref pos);
                    if (len > (ulong)(data.Length - pos)) throw new InvalidDataException("protobuf field runs past the end");
                    yield return new ProtoField(number, wire, len, data.Slice(pos, (int)len));
                    pos += (int)len;
                    break;
                case 5:
                    Need(pos, 4);
                    yield return new ProtoField(number, wire, BinaryPrimitives.ReadUInt32LittleEndian(data.Span[pos..]), default);
                    pos += 4;
                    break;
                default:
                    throw new InvalidDataException($"protobuf wire type {wire} is unknown");
            }
        }
    }

    private void Need(int pos, int n)
    {
        if (pos + n > data.Length) throw new InvalidDataException("protobuf field runs past the end");
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> s, ref int pos)
    {
        ulong v = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (pos >= s.Length) throw new InvalidDataException("protobuf varint runs past the end");
            var b = s[pos++];
            v |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) return v;
        }
        throw new InvalidDataException("protobuf varint is too long");
    }

    public ProtoField? Field(int number)
    {
        ProtoField? last = null;
        foreach (var f in Fields())
            if (f.Number == number) last = f;
        return last;
    }

    public ulong UInt(int number) => Field(number)?.Value ?? 0;

    public bool Bool(int number) => UInt(number) != 0;

    public string? String(int number) => Field(number) is { Wire: 2 } f ? f.Text : null;

    public ProtoMessage? Message(int number) => Field(number) is { Wire: 2 } f ? f.Message : null;

    public IEnumerable<ProtoMessage> Messages(int number) => Fields().Where(f => f.Number == number && f.Wire == 2).Select(f => f.Message);

    public IEnumerable<string> Strings(int number) => Fields().Where(f => f.Number == number && f.Wire == 2).Select(f => f.Text);
}
