namespace FaceVerify.TestSupport;

/// <summary>
/// Minimal header-only PNG/JPEG payloads for validation and API tests. They are not valid
/// decodable images; they only carry the magic bytes and dimensions the API inspects.
/// </summary>
public static class TestImages
{
    public static byte[] Png(int width, int height, int totalBytes = 2048)
    {
        var bytes = new byte[Math.Max(totalBytes, 64)];
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(bytes);
        bytes[8] = 0;
        bytes[9] = 0;
        bytes[10] = 0;
        bytes[11] = 13;
        "IHDR"u8.CopyTo(bytes.AsSpan(12));
        WriteBigEndian(bytes, 16, width);
        WriteBigEndian(bytes, 20, height);
        return bytes;
    }

    public static byte[] Jpeg(int width, int height, int totalBytes = 2048)
    {
        var bytes = new byte[Math.Max(totalBytes, 128)];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xC0;
        bytes[4] = 0x00;
        bytes[5] = 0x11;
        bytes[6] = 8;
        bytes[7] = (byte)(height >> 8);
        bytes[8] = (byte)height;
        bytes[9] = (byte)(width >> 8);
        bytes[10] = (byte)width;
        bytes[11] = 3;
        return bytes;
    }

    private static void WriteBigEndian(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }
}
