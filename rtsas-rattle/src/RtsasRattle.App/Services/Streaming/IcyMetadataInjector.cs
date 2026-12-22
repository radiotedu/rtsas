using System.Buffers.Binary;

namespace RtsasRattle.Services.Streaming;

public static class IcyMetadataInjector
{
    public const int DefaultMetaInterval = 8192;

    public static int TryParseOggHeaderLength(byte[] data)
    {
        var offset = 0;
        var pageCount = 0;
        while (offset + 27 <= data.Length)
        {
            if (data[offset] != 0x4F || data[offset + 1] != 0x67 || data[offset + 2] != 0x67 || data[offset + 3] != 0x53)
                break;
            var segmentCount = data[offset + 26];
            if (offset + 27 + segmentCount > data.Length)
                break;
            var bodyLength = 0;
            for (var i = 0; i < segmentCount; i++)
                bodyLength += data[offset + 27 + i];
            var totalPageSize = 27 + segmentCount + bodyLength;
            if (offset + totalPageSize > data.Length)
                break;

            var granule = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset + 6, 8));
            var pageSeq = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 18, 4));
            pageCount++;
            offset += totalPageSize;
            if (pageCount >= 3 || (pageCount >= 2 && granule > 0) || pageSeq >= 2)
                return offset;
        }
        return 0;
    }
}
