using System;

namespace IVUnity.Diagnostics
{
    public static class ProcessMemory
    {
        // Supplied by the native backend when the OS exposes per-process headroom.
        public static Func<ulong> AvailableBytes { get; set; }
    }
}
