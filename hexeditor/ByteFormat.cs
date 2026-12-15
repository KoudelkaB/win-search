using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HexEditor;

internal sealed record ByteFormat(string Name, int Size = 0, bool BigEndian = false)
{
    static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    public static readonly ByteFormat[] Text = [new("Hex"), new("UTF-8"), new("UTF-16 LE")];
    public static readonly ByteFormat[] Numbers =
    [
        new("Int8", 1), new("UInt8", 1), new("Int16", 2), new("UInt16", 2),
        new("Int32", 4), new("UInt32", 4), new("Int64", 8), new("UInt64", 8),
        new("Float32", 4), new("Float64", 8)
    ];
    public static readonly ByteFormat[] All = [.. Text, .. Numbers,
        .. Numbers.Where(f => f.Size > 1).Select(f => f with { BigEndian = true })];

    public override string ToString() => Size < 2 ? Name : Name + (BigEndian ? " BE" : " LE");

    public byte[] Encode(string value)
    {
        if (Name == "Hex") return Convert.FromHexString(Regex.Replace(value, @"\s+", ""));
        if (Name == "UTF-8") return Encoding.UTF8.GetBytes(value);
        if (Name == "UTF-16 LE") return Encoding.Unicode.GetBytes(value);
        value = value.Trim();
        if (value.Contains('\0')) throw new FormatException();
        byte[] bytes = Name switch
        {
            "Int8" => [unchecked((byte)sbyte.Parse(value, Culture))],
            "UInt8" => [byte.Parse(value, Culture)],
            "Int16" => BitConverter.GetBytes(short.Parse(value, Culture)),
            "UInt16" => BitConverter.GetBytes(ushort.Parse(value, Culture)),
            "Int32" => BitConverter.GetBytes(int.Parse(value, Culture)),
            "UInt32" => BitConverter.GetBytes(uint.Parse(value, Culture)),
            "Int64" => BitConverter.GetBytes(long.Parse(value, Culture)),
            "UInt64" => BitConverter.GetBytes(ulong.Parse(value, Culture)),
            "Float32" => BitConverter.GetBytes((float)ParseFloat(value, true)),
            "Float64" => BitConverter.GetBytes(ParseFloat(value, false)),
            _ => throw new FormatException()
        };
        if (BigEndian == BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return bytes;
    }

    static double ParseFloat(string value, bool single)
    {
        double n = single ? float.Parse(value, NumberStyles.Float, Culture) : double.Parse(value, NumberStyles.Float, Culture);
        if (double.IsInfinity(n) && value is not ("Infinity" or "+Infinity" or "-Infinity")) throw new OverflowException();
        if (n == 0 && value.Split('e', 'E')[0].Any(c => c is >= '1' and <= '9')) throw new OverflowException();
        return n;
    }

    public string Decode(ReadOnlySpan<byte> bytes)
    {
        if (Name == "Hex") return string.Join(' ', bytes.ToArray().Select(b => b.ToString("X2")));
        if (Name == "UTF-8") return Encoding.UTF8.GetString(bytes);
        if (Name == "UTF-16 LE") return Encoding.Unicode.GetString(bytes);
        Span<byte> data = stackalloc byte[Size];
        bytes[..Size].CopyTo(data);
        if (BigEndian == BitConverter.IsLittleEndian) data.Reverse();
        return Name switch
        {
            "Int8" => unchecked((sbyte)data[0]).ToString(Culture),
            "UInt8" => data[0].ToString(Culture),
            "Int16" => BitConverter.ToInt16(data).ToString(Culture),
            "UInt16" => BitConverter.ToUInt16(data).ToString(Culture),
            "Int32" => BitConverter.ToInt32(data).ToString(Culture),
            "UInt32" => BitConverter.ToUInt32(data).ToString(Culture),
            "Int64" => BitConverter.ToInt64(data).ToString(Culture),
            "UInt64" => BitConverter.ToUInt64(data).ToString(Culture),
            "Float32" => BitConverter.ToSingle(data).ToString("R", Culture),
            "Float64" => BitConverter.ToDouble(data).ToString("R", Culture),
            _ => throw new FormatException()
        };
    }
}
