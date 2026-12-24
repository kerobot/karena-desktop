using System.Text;

internal static class WavReader
{
    public static float[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.ASCII);
        if (new string(reader.ReadChars(4)) != "RIFF")
            throw new InvalidDataException("Expected a RIFF WAV file.");
        var riffEnd = 8L + reader.ReadUInt32();
        if (riffEnd > stream.Length || new string(reader.ReadChars(4)) != "WAVE")
            throw new InvalidDataException("Invalid WAV header.");

        bool formatOk = false;
        long dataOffset = -1;
        uint dataLength = 0;
        while (stream.Position + 8 <= riffEnd)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadUInt32();
            var end = stream.Position + size;
            if (end + (size & 1) > riffEnd)
                throw new InvalidDataException("Truncated WAV chunk.");
            if (id == "fmt ")
            {
                if (size < 16) throw new InvalidDataException("Invalid WAV format chunk.");
                var format = reader.ReadUInt16();
                var channels = reader.ReadUInt16();
                var rate = reader.ReadUInt32();
                reader.ReadUInt32();
                var align = reader.ReadUInt16();
                var bits = reader.ReadUInt16();
                formatOk = format == 1 && channels == 1 && rate == 16000 && bits == 16 && align == 2;
            }
            else if (id == "data")
            {
                dataOffset = stream.Position;
                dataLength = size;
            }
            stream.Position = end + (size & 1);
        }
        if (!formatOk || dataOffset < 0 || dataLength % 2 != 0)
            throw new InvalidDataException("WAV must be 16 kHz, mono, 16-bit PCM.");
        stream.Position = dataOffset;
        var samples = new float[checked((int)(dataLength / 2))];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = reader.ReadInt16() / 32768f;
        return samples;
    }
}
