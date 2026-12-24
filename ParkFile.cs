using System;
using System.IO;
using Unity.Collections;
using UnityEngine;

namespace LoadSpeed
{
    // Shared temporary file for bytes parked by BundleTextures and BundleModels. One file per game process, opened on
    // the first park and deleted when the process lets go of it. Every access holds Gate, because BinaryData.Bytes may be
    // read from worker threads. Parked bytes are never reused: their space stays in the file.
    internal static class ParkFile
    {
        private const int ChunkSize = 1 << 20;
        private static readonly object Gate = new object();
        private static FileStream file;
        private static byte[] chunk;

        // Appends the bytes to the file and returns their offset.
        internal static long Park(byte[] bytes)
        {
            lock (Gate)
            {
                var stream = Open();
                var offset = stream.Length;
                stream.Position = offset;
                stream.Write(bytes, 0, bytes.Length);
                return offset;
            }
        }

        // Appends the raw bytes through one reused chunk, so no managed copy of the whole texture is made.
        internal static long Park(NativeArray<byte> raw)
        {
            lock (Gate)
            {
                var stream = Open();
                var offset = stream.Length;
                stream.Position = offset;
                if (chunk == null) chunk = new byte[ChunkSize];
                for (var done = 0; done < raw.Length;)
                {
                    var n = Math.Min(ChunkSize, raw.Length - done);
                    NativeArray<byte>.Copy(raw, done, chunk, 0, n);
                    stream.Write(chunk, 0, n);
                    done += n;
                }
                return offset;
            }
        }

        // Returns a fresh array with the bytes at the offset. Nothing is kept by the file.
        internal static byte[] Read(long offset, int length)
        {
            lock (Gate)
            {
                if (file == null) throw new InvalidOperationException("no parked file");
                file.Position = offset;
                var bytes = new byte[length];
                for (var got = 0; got < bytes.Length;)
                {
                    var n = file.Read(bytes, got, bytes.Length - got);
                    if (n <= 0) throw new EndOfStreamException("temporary file ended early");
                    got += n;
                }
                return bytes;
            }
        }

        internal static string Describe()
        {
            lock (Gate) return file == null ? "(no file)" : file.Name;
        }

        private static FileStream Open()
        {
            if (file != null) return file;
            var path = Path.Combine(Application.temporaryCachePath, "LoadSpeed-parked-" + System.Diagnostics.Process.GetCurrentProcess().Id + ".bin");
            file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
            return file;
        }
    }
}
