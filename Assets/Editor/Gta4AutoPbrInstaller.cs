using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

internal static class Gta4AutoPbrInstaller
{
    internal const string Folder = "z_gta4rtx_autopbr";
    private const string Repository = "xoxor4d/gta4-rtx-autopbr-mod";
    internal const string RepositoryUrl = "https://github.com/" + Repository;
    private const string PackPrefix = "mods/" + Folder + "/";
    private const string Api = "https://api.github.com/repos/" + Repository;

    [Serializable] private sealed class Revision { public string sha; }
    [Serializable] private sealed class Tree { public bool truncated; public Blob[] tree; }
    [Serializable] private sealed class Blob { public string path, type, sha; public int size; }

    internal static bool Exists(string path) =>
        File.Exists(Path.Combine(path, "associations.json")) &&
        File.Exists(Path.Combine(path, "mod.usda")) &&
        Directory.Exists(Path.Combine(path, "assets"));

    internal static async Task InstallAsync(string destination, string work,
        IProgress<string> progress, CancellationToken token)
    {
        if (Exists(destination)) return;
        if (Directory.Exists(destination))
            throw new IOException("目标目录已有不完整的 AutoPBR。请先把它移开，再导入。");

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GTA4Unity-Editor/1.0");
        progress.Report("正在读取作者仓库的文件清单…");
        var revision = JsonUtility.FromJson<Revision>(await ReadString(http, Api + "/commits/master", token));
        if (revision?.sha == null || revision.sha.Length != 40 || !revision.sha.All(Uri.IsHexDigit))
            throw new InvalidDataException("无法确定 AutoPBR 仓库版本。");
        var tree = JsonUtility.FromJson<Tree>(await ReadString(http, Api + "/git/trees/" + revision.sha + "?recursive=1", token));
        if (tree?.tree == null || tree.truncated) throw new InvalidDataException("作者仓库的文件清单不完整。");
        var manifest = tree.tree
            .Where(blob => blob.type == "blob" && blob.path.StartsWith(PackPrefix, StringComparison.Ordinal))
            .ToDictionary(blob => blob.path.Substring(PackPrefix.Length), StringComparer.OrdinalIgnoreCase);
        if (!manifest.ContainsKey("mod.usda") || !manifest.ContainsKey("associations.json") ||
            !manifest.Keys.Any(path => path.StartsWith("assets/", StringComparison.Ordinal)))
            throw new InvalidDataException("官方仓库中没有找到完整的 AutoPBR 目录。");

        string session = Path.Combine(work, revision.sha);
        string archive = Path.Combine(session, "download.zip");
        string staging = Path.Combine(session, Folder);
        Directory.CreateDirectory(staging);
        foreach (string path in manifest.Keys) LocalPath(staging, path);
        if (!File.Exists(archive) && !Directory.EnumerateFiles(staging).Any() &&
            !Directory.EnumerateDirectories(staging).Any())
        {
            try
            {
                await DownloadArchive(http, revision.sha, archive, progress, token);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException)
            {
                if (!File.Exists(archive) || new FileInfo(archive).Length == 0) throw;
                progress.Report("整包传输中断，正在校验已下载的部分…");
            }
        }

        if (File.Exists(archive))
        {
            progress.Report("正在解压并校验作者贴图…");
            ExtractArchive(archive, staging, manifest, token);
        }

        var missing = new ConcurrentQueue<KeyValuePair<string, Blob>>();
        foreach (var entry in manifest)
        {
            token.ThrowIfCancellationRequested();
            string path = LocalPath(staging, entry.Key);
            if (!File.Exists(path) || new FileInfo(path).Length != entry.Value.size ||
                !Matches(File.ReadAllBytes(path), entry.Value))
                missing.Enqueue(entry);
        }
        int pending = missing.Count;
        int completed = 0;
        if (pending > 0)
        {
            progress.Report($"正在从官方仓库补齐 0 / {pending:N0} 个文件…");
            var workers = Enumerable.Range(0, Math.Min(pending, 16)).Select(_ => Fill()).ToArray();
            await Task.WhenAll(workers);
        }

        token.ThrowIfCancellationRequested();
        if (!Exists(staging)) throw new InvalidDataException("AutoPBR 安装校验失败。");
        Directory.CreateDirectory(Path.GetDirectoryName(destination));
        Directory.Move(staging, destination);
        if (File.Exists(archive)) File.Delete(archive);
        progress.Report($"AutoPBR 导入完成，共校验 {manifest.Count:N0} 个文件。");

        async Task Fill()
        {
            while (missing.TryDequeue(out var entry))
            {
                token.ThrowIfCancellationRequested();
                string relative = string.Join("/", (PackPrefix + entry.Key).Split('/').Select(Uri.EscapeDataString));
                string url = $"https://raw.githubusercontent.com/{Repository}/{revision.sha}/{relative}";
                var bytes = await DownloadBlob(http, url, entry.Value, token);
                Write(staging, entry.Key, bytes);
                int current = Interlocked.Increment(ref completed);
                if (current % 50 == 0 || current == pending)
                    progress.Report($"正在从官方仓库补齐 {current:N0} / {pending:N0} 个文件…");
            }
        }
    }

    private static async Task<string> ReadString(HttpClient http, string url, CancellationToken token)
    {
        using var response = await http.GetAsync(url, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task DownloadArchive(HttpClient http, string revision, string file,
        IProgress<string> progress, CancellationToken token)
    {
        using var response = await http.GetAsync("https://codeload.github.com/" + Repository + "/zip/" + revision,
            HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync();
        using var output = File.Create(file);
        var buffer = new byte[1024 * 1024];
        for (int mb = -1;;)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            int read;
            try { read = await input.ReadAsync(buffer, 0, buffer.Length, deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("官方压缩包下载超时。"); }
            if (read == 0) break;
            await output.WriteAsync(buffer, 0, read, token);
            int current = (int)(output.Length / (1024 * 1024));
            if (current == mb) continue;
            mb = current;
            progress.Report($"正在下载 AutoPBR，已接收 {mb:N0} MiB…");
        }
    }

    private static async Task<byte[]> DownloadBlob(HttpClient http, string url, Blob blob, CancellationToken token)
    {
        for (int attempt = 0;; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                using var response = await http.GetAsync(url, deadline.Token);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync();
                if (!Matches(bytes, blob)) throw new InvalidDataException("AutoPBR 文件校验失败: " + blob.path);
                return bytes;
            }
            catch (Exception exception) when (attempt < 3 && !token.IsCancellationRequested &&
                (exception is IOException or HttpRequestException or OperationCanceledException))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token);
            }
        }
    }

    // A dropped transfer can still contain complete ZIP entries even without a central directory.
    private static void ExtractArchive(string archive, string staging, Dictionary<string, Blob> manifest,
        CancellationToken token)
    {
        using var reader = new BinaryReader(File.OpenRead(archive));
        var stream = reader.BaseStream;
        while (stream.Length - stream.Position >= 30 && reader.ReadUInt32() == 0x04034b50)
        {
            token.ThrowIfCancellationRequested();
            reader.ReadUInt16();
            ushort flags = reader.ReadUInt16();
            ushort method = reader.ReadUInt16();
            reader.ReadUInt32();
            reader.ReadUInt32();
            uint compressed = reader.ReadUInt32();
            uint uncompressed = reader.ReadUInt32();
            ushort nameLength = reader.ReadUInt16();
            ushort extraLength = reader.ReadUInt16();
            if ((flags & 9) != 0 || compressed == uint.MaxValue || uncompressed == uint.MaxValue ||
                stream.Length - stream.Position < (long)nameLength + extraLength + compressed) break;
            string name = Encoding.UTF8.GetString(reader.ReadBytes(nameLength));
            stream.Seek(extraLength, SeekOrigin.Current);
            long next = stream.Position + compressed;
            int separator = name.IndexOf('/');
            string path = separator < 0 ? "" : name.Substring(separator + 1);
            if (path.StartsWith(PackPrefix, StringComparison.Ordinal) &&
                manifest.TryGetValue(path.Substring(PackPrefix.Length), out var blob) &&
                uncompressed == blob.size && compressed <= 64 * 1024 * 1024 && (method == 0 || method == 8))
            {
                try
                {
                    var bytes = reader.ReadBytes((int)compressed);
                    if (method == 8)
                    {
                        using var input = new MemoryStream(bytes);
                        using var inflate = new DeflateStream(input, CompressionMode.Decompress);
                        var decoded = new byte[blob.size];
                        int position = 0;
                        int read;
                        while (position < decoded.Length &&
                            (read = inflate.Read(decoded, position, decoded.Length - position)) > 0) position += read;
                        bytes = position == decoded.Length && inflate.ReadByte() < 0 ? decoded : Array.Empty<byte>();
                    }
                    if (Matches(bytes, blob)) Write(staging, path.Substring(PackPrefix.Length), bytes);
                }
                catch (InvalidDataException) { /* The official individual file will replace this entry. */ }
            }
            stream.Position = next;
        }
    }

    private static bool Matches(byte[] bytes, Blob blob)
    {
        if (bytes.Length != blob.size) return false;
        byte[] header = Encoding.ASCII.GetBytes("blob " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\0");
        using var sha = SHA1.Create();
        sha.TransformBlock(header, 0, header.Length, null, 0);
        sha.TransformFinalBlock(bytes, 0, bytes.Length);
        return string.Equals(BitConverter.ToString(sha.Hash).Replace("-", ""), blob.sha, StringComparison.OrdinalIgnoreCase);
    }

    private static string LocalPath(string root, string relative)
    {
        if (relative.IndexOf((char)92) >= 0 || relative.Contains(":") ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("AutoPBR 资源路径不安全。");
        return Path.Combine(root, relative);
    }

    private static void Write(string root, string relative, byte[] bytes)
    {
        string path = LocalPath(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
    }
}
