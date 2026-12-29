using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Timberborn.Modding;
using UnityEngine;

namespace LoadSpeed
{
    // The first open of a mod file after a while takes about 5 ms (Windows' antivirus, most likely), on the main thread.
    // Background threads open the enabled mods' files from the first moment the mod list is known, so that wait is over
    // before the game asks for them. They only open: reading costs next to nothing after that (2026-12-27: 1,500 files,
    // open 7,119 ms, read 85 ms), and it would load slow disks and fill memory. Nothing in the game changes.
    internal static class ReadAhead
    {
        internal static bool Enabled = true;
        private static int started;
        private static readonly HashSet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".json", ".timbermesh", ".png", ".jpg", ".jpeg", ".csv", ".txt" };

        private sealed class Pass
        {
            public string[] Paths;
            public int Next = -1;
            public int Failures, Slow;
            public long OpenTicks;
        }

        internal static void Start(ModRepository mods)
        {
            if (!Enabled || Interlocked.Exchange(ref started, 1) == 1) return;
            try
            {
                // Paths are copied to strings here: no game object reaches a worker thread.
                var folders = mods.EnabledMods.Select(m => m.ModDirectory.Directory.FullName).Distinct().ToArray();
                var thread = new Thread(() => Run(folders)) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal, Name = "LoadSpeed read ahead" };
                thread.Start();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LoadSpeed] read ahead not started: " + e.Message);
            }
        }

        private static void Run(string[] folders)
        {
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var pass = new Pass();
                var files = new List<string>();
                foreach (var folder in folders)
                {
                    try
                    {
                        files.AddRange(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => Extensions.Contains(Path.GetExtension(f))).ToArray());
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref pass.Failures);
                    }
                }
                pass.Paths = files.ToArray();
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                var others = new Thread[threads - 1];
                for (int i = 0; i < others.Length; i++)
                {
                    others[i] = new Thread(() => Work(pass)) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal, Name = "LoadSpeed read ahead" };
                    others[i].Start();
                }
                Work(pass);
                foreach (var other in others) other.Join();
                Debug.Log($"[LoadSpeed] read ahead: files={pass.Paths.Length} ms={watch.ElapsedMilliseconds} slowOpens={pass.Slow} openMs={pass.OpenTicks * 1000 / System.Diagnostics.Stopwatch.Frequency} failures={pass.Failures} threads={threads}");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LoadSpeed] read ahead stopped: " + e.Message);
            }
        }

        private static void Work(Pass pass)
        {
            try
            {
                while (true)
                {
                    int index = Interlocked.Increment(ref pass.Next);
                    if (index >= pass.Paths.Length) return;
                    try
                    {
                        long start = System.Diagnostics.Stopwatch.GetTimestamp();
                        new FileStream(pass.Paths[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1).Dispose();
                        long open = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                        Interlocked.Add(ref pass.OpenTicks, open);
                        if (open > System.Diagnostics.Stopwatch.Frequency / 1000) Interlocked.Increment(ref pass.Slow);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref pass.Failures);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LoadSpeed] read ahead worker stopped: " + e.Message);
            }
        }
    }
}
