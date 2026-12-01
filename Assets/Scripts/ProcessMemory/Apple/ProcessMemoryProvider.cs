using System;
using System.Runtime.InteropServices;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace IVUnity.Diagnostics
{
    internal static class ProcessMemoryProvider
    {
        [DllImport("__Internal")]
        private static extern UIntPtr os_proc_available_memory();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Register() => ProcessMemory.AvailableBytes = () => os_proc_available_memory().ToUInt64();
    }
}
