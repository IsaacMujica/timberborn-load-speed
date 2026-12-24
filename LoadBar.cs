using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Timberborn.SceneLoading;
using UnityEngine;
using UnityEngine.UIElements;

namespace LoadSpeed
{
    // T3MP draws its loading bar in its own native window (NativeLoadProgressWindow), because the main thread
    // is blocked while a save loads. That window is TOPMOST, shown only while the game is the foreground window, and
    // placed 36 px above the bottom of the game window, where it covers the loading tip. This replaces it with the
    // same bar, fed by the same T3MP progress data, that (1) stays visible on top while the save loads, even when another window has focus or covers the game, and (2) sits under the
    // "Loading" label, measured from the loading screen's own layout, instead of on the tip.
    // T3MP keeps tracking progress; only its window is not started (or stopped if it already started).
    internal static class LoadBar
    {
        internal static bool Enabled = true;
        private static MethodInfo snapshot;
        private static FieldInfo viewWindow, viewCompleted;
        private static int phases = 7;
        // Loading label in client pixels; -1 until the loading screen has a layout.
        private static int labelLeft = -1, labelBottom = -1, labelWidth = -1, tipTop = -1, tipBottom = -1;
        private static volatile bool stopping;
        private static int started;

        internal static void Install(Harmony harmony)
        {
            var window = Types.ByName("T3MP.Loading.NativeLoadProgressWindow");
            var progress = Types.ByName("T3MP.Loading.LoadProgress");
            var view = Types.ByName("T3MP.Loading.LoadProgress+View");
            if (window == null && progress == null && view == null) { Debug.Log("[LoadSpeed] T3MP not installed; its loading bar fix stays off"); return; }
            if (window == null || progress == null || view == null) throw new InvalidOperationException("T3MP load progress not found");
            snapshot = AccessTools.Method(progress, "Snapshot") ?? throw new MissingMethodException("LoadProgress.Snapshot");
            viewWindow = AccessTools.Field(view, "GameWindow") ?? throw new MissingFieldException("View.GameWindow");
            viewCompleted = AccessTools.Field(view, "Completed") ?? throw new MissingFieldException("View.Completed");
            var count = AccessTools.Field(progress, "PhaseCount");
            if (count != null) phases = Convert.ToInt32(count.IsLiteral ? count.GetRawConstantValue() : count.GetValue(null));
            if (!Enabled) return;
            harmony.Patch(AccessTools.Method(window, "Start"), prefix: new HarmonyMethod(typeof(LoadBar), nameof(SkipStart)));
            // T3MP may have started before this mod: stop its window thread the way its own Stop does.
            var startedField = AccessTools.Field(window, "_started");
            if (startedField != null && (int)startedField.GetValue(null) != 0)
            {
                AccessTools.Field(window, "_stopping")?.SetValue(null, true);
                (AccessTools.Field(window, "Wake")?.GetValue(null) as EventWaitHandle)?.Set();
            }
            harmony.Patch(AccessTools.Method(typeof(LoadingScreen), "Enable"), postfix: new HarmonyMethod(typeof(LoadBar), nameof(Track)));
            Application.quitting += () => stopping = true;
            if (Interlocked.Exchange(ref started, 1) == 0) new Thread(Run) { IsBackground = true, Name = "LoadSpeed load bar" }.Start();
        }

        private static bool SkipStart() => false;

        private static Label label;
        private static VisualElement tip;

        // Main thread: measure the loading label and the tip whenever their layout changes. The loading screen
        // lives for the whole session (DontDestroyOnLoad), so the callbacks are registered once.
        private static void Track(VisualElement ____root)
        {
            var found = ____root?.Q<Label>("LoadingLabel");
            if (found == null) return;
            if (found != label)
            {
                label = found;
                tip = ____root.Q<VisualElement>("TipWrapper");
                label.RegisterCallback<GeometryChangedEvent>(Measure);
                tip?.RegisterCallback<GeometryChangedEvent>(Measure);
            }
            Measure(null);
        }

        private static void Measure(GeometryChangedEvent _)
        {
            var panel = label?.panel?.visualTree;
            if (panel == null || !(panel.worldBound.width > 0) || float.IsNaN(label.worldBound.width)) return;
            var scale = Screen.width / panel.worldBound.width;
            var b = label.worldBound;
            labelLeft = (int)(b.xMin * scale); labelWidth = (int)(b.width * scale); labelBottom = (int)(b.yMax * scale);
            var shown = tip != null && tip.resolvedStyle.display == DisplayStyle.Flex && !float.IsNaN(tip.worldBound.yMin);
            tipTop = shown ? (int)(tip.worldBound.yMin * scale) : -1;
            tipBottom = shown ? (int)(tip.worldBound.yMax * scale) : -1;
        }

        private static void Run()
        {
            var window = IntPtr.Zero;
            try
            {
                var controls = new CommonControls { Size = 8, Classes = 0x20 }; // ICC_PROGRESS_CLASS
                InitCommonControlsEx(ref controls);
                window = CreateWindowExW(0x08000088, "STATIC", "LoadSpeed load bar", 0x80000000, 0, 0, 360, 14, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (window == IntPtr.Zero) throw new InvalidOperationException("CreateWindow failed: " + Marshal.GetLastWin32Error());
                var scale = 1.0;
                try { scale = Math.Max(1.0, GetDpiForWindow(window) / 96.0); } catch { }
                int width = (int)Math.Round(360 * scale), height = (int)Math.Round(14 * scale), gap = (int)Math.Round(12 * scale);
                var bar = CreateWindowExW(0, "msctls_progress32", "", 0x50000001, 0, 0, width, height, window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                SendMessageW(bar, 0x406, IntPtr.Zero, new IntPtr(phases)); // PBM_SETRANGE32
                bool shown = false, logged = false; var last = -1;
                while (!stopping && IsWindow(window))
                {
                    while (PeekMessageW(out var message, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref message); DispatchMessageW(ref message); }
                    var view = snapshot.Invoke(null, null);
                    var game = view == null ? IntPtr.Zero : (IntPtr)viewWindow.GetValue(view);
                    var show = game != IntPtr.Zero && IsWindow(game) && IsWindowVisible(game) && !IsIconic(game);
                    if (show)
                    {
                        var completed = (int)viewCompleted.GetValue(view);
                        if (completed != last) { SendMessageW(bar, 0x402, new IntPtr(completed), IntPtr.Zero); last = completed; } // PBM_SETPOS
                        GetClientRect(game, out var client);
                        var origin = new Point();
                        ClientToScreen(game, ref origin);
                        int x, y;
                        if (labelBottom >= 0)
                        {
                            // The tip band spans the bottom of the screen under a top-right label: the bar goes centered
                            // in the strip below the tip text. Without a tip it goes under the label.
                            if (tipBottom > labelBottom) { x = (client.Right - width) / 2; y = Math.Min(tipBottom + gap, client.Bottom - height - gap / 2); }
                            else { x = labelLeft + (labelWidth - width) / 2; y = labelBottom + gap; }
                        }
                        else { x = (client.Right - width) / 2; y = client.Bottom - height - gap / 2; } // layout not measured yet: bottom strip, like the measured case
                        x = Math.Max(0, Math.Min(x, client.Right - width)) + origin.X;
                        y = Math.Max(0, Math.Min(y, client.Bottom - height)) + origin.Y;
                        // Always on top while the save loads, whatever window has focus (the bar must not vanish
                        // when the game loses focus). Re-asserted every tick so other topmost windows do not bury it.
                        var after = new IntPtr(-1); // HWND_TOPMOST
                        var flags = 0x50u; // SWP_NOACTIVATE|SWP_SHOWWINDOW
                        SetWindowPos(window, after, x, y, width, height, flags);
                        shown = true;
                        if (!logged) { Debug.Log("[LoadSpeed] load bar at " + (x - origin.X) + "," + (y - origin.Y) + " size " + width + "x" + height + " label bottom " + labelBottom + " tip " + tipTop + "-" + tipBottom); logged = true; }
                    }
                    else if (shown) { ShowWindow(window, 0); shown = false; last = -1; logged = false; }
                    Thread.Sleep(view != null ? 100 : 250);
                }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] load bar unavailable: " + e.Message); }
            finally { if (window != IntPtr.Zero) DestroyWindow(window); }
        }

        [StructLayout(LayoutKind.Sequential)] private struct CommonControls { public int Size, Classes; }
        [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct Message { public IntPtr Window; public uint Id; public IntPtr WParam, LParam; public uint Time; public int X, Y, Private; }

        [DllImport("comctl32.dll")] private static extern bool InitCommonControlsEx(ref CommonControls controls);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(uint exStyle, string className, string name, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message message, IntPtr window, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Message message);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    }
}
