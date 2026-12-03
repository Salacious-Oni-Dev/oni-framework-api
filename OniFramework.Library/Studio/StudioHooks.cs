using System;

namespace OniFramework.Studio
{
    /// <summary>
    /// The studio runtime (LogicGraph, LogicGraphRunner, KanimClones, KanimPorts) lives in the Library so a
    /// studio building exported to its own mod loads and runs without OniLiveDev.
    /// The two things that code took from the studio mod come in as hooks:
    /// OniLiveDev sets <see cref="Log"/> to its live log and <see cref="BeforeWrite"/> to its undo and backup step;
    /// without the studio a line goes to the game log and a write has no backup.
    /// </summary>
    public static class StudioHooks
    {
        /// <summary>Where the runtime's LIVEDEV-* lines go. Default: the game log.</summary>
        public static Action<string> Log = line => UnityEngine.Debug.Log("[OniFramework.Studio] " + line);

        /// <summary>Called with a file's path just before the runtime rewrites it (PORTS save). Default: nothing.</summary>
        public static Action<string> BeforeWrite;
    }

    internal static class LiveLog
    {
        internal static void Write(string line)
        {
            try { StudioHooks.Log?.Invoke(line); } catch (Exception) { }
        }
    }

    internal static class KanimBackup
    {
        internal static void Before(string path) => StudioHooks.BeforeWrite?.Invoke(path);
    }
}
