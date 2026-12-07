using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

internal sealed class Gta4WindowsDlssBuild : IPreprocessBuildWithReport, IPostprocessBuildWithReport
{
    private const string Version = "310.9.16";
    private const string DllName = "nvngx_dlss.dll";
    private const string ExpectedSha256 = "D00B5B0AB29C3CA101B70C3A5ECB3A01B7EF33766A3383A28A18623083E6123E";
    private const string DownloadUrl = "https://raw.githubusercontent.com/NVIDIA/DLSS/v" + Version +
        "/lib/Windows_x86_64/rel/" + DllName;

    private static string CacheFile => Path.Combine(Application.dataPath, "..", "Library", "NvidiaDLSS", Version, DllName);

    public int callbackOrder => 0;

    public void OnPreprocessBuild(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.StandaloneWindows64) return;

        string cache = CacheFile;
        if (File.Exists(cache) && HasExpectedHash(File.ReadAllBytes(cache))) return;

        byte[] runtime;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            runtime = client.GetByteArrayAsync(DownloadUrl).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            throw new BuildFailedException($"Could not download NVIDIA DLSS {Version}: {error.Message}");
        }

        if (!HasExpectedHash(runtime))
            throw new BuildFailedException($"NVIDIA DLSS {Version} failed SHA-256 verification.");

        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        File.WriteAllBytes(cache, runtime);
    }

    public void OnPostprocessBuild(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.StandaloneWindows64) return;

        string playerDll = Path.Combine(Path.GetDirectoryName(report.summary.outputPath), DllName);
        if (!File.Exists(playerDll))
            throw new BuildFailedException("Unity did not include its NVIDIA DLSS runtime in the Windows player.");
        File.Copy(CacheFile, playerDll, true);
        string playerData = Path.GetFileNameWithoutExtension(report.summary.outputPath) + "_Data";
        string rhiDirectory = Path.Combine(Path.GetDirectoryName(playerDll), playerData, "Plugins", "x86_64");
        if (File.Exists(Path.Combine(rhiDirectory, "UnityRHI.dll")))
            File.Copy(CacheFile, Path.Combine(rhiDirectory, DllName), true);
    }

    private static bool HasExpectedHash(byte[] runtime)
    {
        using var sha256 = SHA256.Create();
        return BitConverter.ToString(sha256.ComputeHash(runtime)).Replace("-", "") == ExpectedSha256;
    }
}
