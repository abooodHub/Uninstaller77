using System.IO;

namespace WinUninstaller.Services;

internal static class BoundedFile
{
    internal static byte[] Read(string path, int limit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(stream, limit);
    }

    internal static byte[] Read(Stream stream, int limit)
    {
        var length = stream.Length - stream.Position;
        if (length < 0 || length > limit) throw new IOException("File exceeds the supported size limit.");
        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("File changed during the read.");
        return bytes;
    }
}
