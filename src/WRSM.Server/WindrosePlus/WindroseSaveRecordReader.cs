using System.Buffers.Binary;
using System.Text;

namespace WRSM.Server.WindrosePlus;

internal sealed record WindroseSaveBuilding(string ItemPath, double X, double Y, double Z);

/// <summary>
/// Reads whole records out of a Windrose world save file. The game stores each dropped item and each chest as one BSON
/// document, and player buildings as a packed list. Reading a record by its own length is what keeps the details of one
/// object from being mistaken for those of the object stored next to it.
/// </summary>
internal static class WindroseSaveRecordReader
{
    private const int LengthPrefixBytes = 4;
    private const int MaxDocumentBytes = 16 * 1024 * 1024;
    private const int MaxDepth = 32;

    // Packed building: X, Y, Z (tenths of a unit) and yaw as int32, then the int32 length of the item path, then the path.
    private const int BuildingPrefixBytes = 20;
    private const double BuildingUnitsPerWorldUnit = 10;
    private const int MaxItemPathBytes = 512;

    /// <summary>Every readable document whose first field is <paramref name="firstField"/> of the given BSON type.</summary>
    public static IEnumerable<IReadOnlyDictionary<string, object?>> ReadDocuments(byte[] bytes, byte type, string firstField)
    {
        var token = new byte[firstField.Length + 2];
        token[0] = type;
        Encoding.ASCII.GetBytes(firstField, token.AsSpan(1));
        for (var index = IndexOf(bytes, token, 0); index >= 0; index = IndexOf(bytes, token, index + 1))
        {
            if (index >= LengthPrefixBytes &&
                TryReadDocument(bytes.AsSpan(index - LengthPrefixBytes), 0, out var document, out _))
            {
                yield return document;
            }
        }
    }

    /// <summary>Every player building whose item path contains <paramref name="itemPathPart"/>.</summary>
    public static IEnumerable<WindroseSaveBuilding> ReadBuildings(byte[] bytes, string itemPathPart)
    {
        var token = Encoding.ASCII.GetBytes(itemPathPart);
        var pathEnd = 0;
        for (var index = IndexOf(bytes, token, 0); index >= 0; index = IndexOf(bytes, token, Math.Max(index + 1, pathEnd)))
        {
            if (TryReadBuilding(bytes, index, out var building, out pathEnd))
            {
                yield return building;
            }
        }
    }

    private static bool TryReadBuilding(byte[] bytes, int index, out WindroseSaveBuilding building, out int pathEnd)
    {
        building = new WindroseSaveBuilding("", 0, 0, 0);
        pathEnd = index + 1;
        var start = index;
        while (start > 0 && index - start < MaxItemPathBytes && IsPathByte(bytes[start - 1]))
        {
            start -= 1;
        }

        var end = index;
        while (end < bytes.Length && end - start < MaxItemPathBytes && IsPathByte(bytes[end]))
        {
            end += 1;
        }

        pathEnd = end;
        if (start < BuildingPrefixBytes ||
            end >= bytes.Length ||
            bytes[end] != 0 ||
            ReadInt32(bytes, start - LengthPrefixBytes) != end - start)
        {
            return false;
        }

        var prefix = start - BuildingPrefixBytes;
        building = new WindroseSaveBuilding(
            Encoding.ASCII.GetString(bytes, start, end - start),
            ReadInt32(bytes, prefix) / BuildingUnitsPerWorldUnit,
            ReadInt32(bytes, prefix + 4) / BuildingUnitsPerWorldUnit,
            ReadInt32(bytes, prefix + 8) / BuildingUnitsPerWorldUnit);
        return true;
    }

    private static bool IsPathByte(byte value)
    {
        return char.IsAsciiLetterOrDigit((char)value) || value is (byte)'/' or (byte)'_' or (byte)'.';
    }

    private static bool TryReadDocument(
        ReadOnlySpan<byte> bytes,
        int depth,
        out IReadOnlyDictionary<string, object?> document,
        out int length)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        document = fields;
        length = 0;
        if (depth > MaxDepth || bytes.Length < LengthPrefixBytes + 1)
        {
            return false;
        }

        length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (length < LengthPrefixBytes + 1 || length > MaxDocumentBytes || length > bytes.Length || bytes[length - 1] != 0)
        {
            return false;
        }

        var body = bytes[LengthPrefixBytes..(length - 1)];
        while (body.Length > 0)
        {
            var type = body[0];
            var nameLength = body[1..].IndexOf((byte)0);
            if (nameLength < 0)
            {
                return false;
            }

            var name = Encoding.UTF8.GetString(body.Slice(1, nameLength));
            body = body[(nameLength + 2)..];
            if (!TryReadValue(type, body, depth, out var value, out var valueLength))
            {
                return false;
            }

            fields[name] = value;
            body = body[valueLength..];
        }

        return true;
    }

    private static bool TryReadValue(byte type, ReadOnlySpan<byte> bytes, int depth, out object? value, out int length)
    {
        value = null;
        length = 0;
        switch (type)
        {
            case 0x01 when bytes.Length >= 8:
                value = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                length = 8;
                return true;
            case 0x02 when bytes.Length >= LengthPrefixBytes:
                var textLength = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                if (textLength < 1 || textLength > bytes.Length - LengthPrefixBytes)
                {
                    return false;
                }

                value = Encoding.UTF8.GetString(bytes.Slice(LengthPrefixBytes, textLength - 1));
                length = LengthPrefixBytes + textLength;
                return true;
            case 0x03 or 0x04:
                if (!TryReadDocument(bytes, depth + 1, out var nested, out length))
                {
                    return false;
                }

                value = nested;
                return true;
            case 0x05 when bytes.Length >= LengthPrefixBytes + 1:
                var binaryLength = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                length = LengthPrefixBytes + 1 + Math.Max(0, binaryLength);
                return binaryLength >= 0 && binaryLength <= bytes.Length - LengthPrefixBytes - 1;
            case 0x07:
                length = 12;
                return bytes.Length >= length;
            case 0x08 when bytes.Length >= 1:
                value = bytes[0] != 0;
                length = 1;
                return true;
            case 0x09 or 0x11:
                length = 8;
                return bytes.Length >= length;
            case 0x0A:
                return true;
            case 0x10 when bytes.Length >= 4:
                value = (long)BinaryPrimitives.ReadInt32LittleEndian(bytes);
                length = 4;
                return true;
            case 0x12 when bytes.Length >= 8:
                value = BinaryPrimitives.ReadInt64LittleEndian(bytes);
                length = 8;
                return true;
            default:
                return false;
        }
    }

    private static int ReadInt32(byte[] bytes, int offset)
    {
        return BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
    }

    private static int IndexOf(byte[] bytes, byte[] token, int start)
    {
        if (start >= bytes.Length)
        {
            return -1;
        }

        var index = bytes.AsSpan(start).IndexOf(token);
        return index < 0 ? -1 : start + index;
    }
}
