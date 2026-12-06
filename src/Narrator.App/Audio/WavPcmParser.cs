using System.Buffers.Binary;

namespace Narrator.App.Audio;

internal readonly record struct WavPcmInfo(
    ushort Channels,
    uint SamplesPerSec,
    uint AvgBytesPerSec,
    ushort BlockAlign,
    ushort BitsPerSample,
    int DataOffset,
    int DataSize);

internal static class WavPcmParser
{
    private const ushort PcmFormatTag = 1;

    public static bool TryParse(ReadOnlySpan<byte> wavBytes, out WavPcmInfo info)
    {
        info = default;

        if (wavBytes.Length < 44)
        {
            return false;
        }

        if (!wavBytes[..4].SequenceEqual("RIFF"u8) || !wavBytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return false;
        }

        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(4, 4));
        long riffEnd = 8L + riffSize;
        if (riffSize < 4 || riffEnd > wavBytes.Length)
        {
            return false;
        }

        bool hasFmt = false;
        bool hasData = false;
        ushort channels = 0;
        uint samplesPerSec = 0;
        uint avgBytesPerSec = 0;
        ushort blockAlign = 0;
        ushort bitsPerSample = 0;
        int dataOffset = -1;
        int dataSize = 0;

        long pos = 12;
        while (pos + 8 <= riffEnd)
        {
            ReadOnlySpan<byte> chunkId = wavBytes.Slice((int)pos, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice((int)pos + 4, 4));
            pos += 8;

            long paddedSize = (long)chunkSize + (chunkSize & 1u);
            if (pos + paddedSize > riffEnd)
            {
                return false;
            }

            if (chunkId.SequenceEqual("fmt "u8))
            {
                if (hasFmt || chunkSize < 16)
                {
                    return false;
                }

                ReadOnlySpan<byte> fmt = wavBytes.Slice((int)pos, 16);
                ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[..2]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(2, 2));
                samplesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(4, 4));
                avgBytesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(8, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(14, 2));

                if (formatTag != PcmFormatTag
                    || channels is < 1 or > 2
                    || samplesPerSec == 0
                    || bitsPerSample is not (8 or 16))
                {
                    return false;
                }

                ushort expectedBlockAlign = (ushort)(channels * (bitsPerSample / 8));
                ulong expectedAvgBytesPerSec = (ulong)samplesPerSec * expectedBlockAlign;
                if (blockAlign != expectedBlockAlign || avgBytesPerSec != expectedAvgBytesPerSec)
                {
                    return false;
                }

                hasFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                if (hasData || chunkSize == 0 || chunkSize > int.MaxValue)
                {
                    return false;
                }

                dataOffset = (int)pos;
                dataSize = (int)chunkSize;
                hasData = true;
            }

            pos += paddedSize;
        }

        if (pos != riffEnd || !hasFmt || !hasData || dataSize % blockAlign != 0)
        {
            return false;
        }

        info = new WavPcmInfo(
            channels,
            samplesPerSec,
            avgBytesPerSec,
            blockAlign,
            bitsPerSample,
            dataOffset,
            dataSize);
        return true;
    }
}
