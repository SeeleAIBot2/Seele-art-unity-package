using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Seele.DccBridge.Editor
{
    public sealed class UnityTransferDownloadOptions
    {
        public long maxSingleFileBytes = 1024L * 1024L * 1024L;
        public long maxTotalBytes = 4L * 1024L * 1024L * 1024L;
        public TimeSpan perFileTimeout = TimeSpan.FromMinutes(10);
    }

    public sealed class AssetDownloader
    {
        public async Task<IReadOnlyList<DownloadedTransferFile>> DownloadFilesAsync(
            UnityTransferManifestV1 manifest,
            string targetDirectory,
            CancellationToken cancellationToken,
            UnityTransferDownloadOptions options = null)
        {
            UnityTransferManifestValidator.Validate(manifest);
            options = options ?? new UnityTransferDownloadOptions();
            ValidateLimits(manifest, options);
            Directory.CreateDirectory(targetDirectory);
            EnsureNoReparsePoints(targetDirectory, targetDirectory);

            var downloaded = new List<DownloadedTransferFile>();
            long actualTotal = 0;
            foreach (var file in manifest.files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var normalized = UnityTransferManifestValidator.NormalizeRelativePath(file.path);
                var targetPath = GetSafeTargetPath(targetDirectory, normalized);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                EnsureNoReparsePoints(targetDirectory, Path.GetDirectoryName(targetPath));

                if (!FileMatches(targetPath, file.sizeBytes, file.sha256))
                    await DownloadVerifiedFileAsync(file, targetPath, options, cancellationToken);

                var length = new FileInfo(targetPath).Length;
                actualTotal = checked(actualTotal + length);
                if (actualTotal > options.maxTotalBytes)
                    throw new InvalidOperationException("Unity transfer payload exceeds the configured total download limit.");

                downloaded.Add(new DownloadedTransferFile
                {
                    descriptor = file,
                    absolutePath = targetPath,
                    assetPath = AssetImporter.ToUnityAssetPath(targetPath),
                });
            }
            return downloaded;
        }

        // Legacy local-MVP entry point. Production Transfer v1 does not use this overload.
        public async Task<IReadOnlyList<string>> DownloadFilesAsync(SeeleAssetManifest manifest, string targetDirectory)
        {
            if (manifest.files == null || manifest.files.Count == 0)
                throw new InvalidOperationException("Manifest does not contain downloadable files.");
            Directory.CreateDirectory(targetDirectory);
            var downloaded = new List<string>();
            foreach (var file in manifest.files)
            {
                if (string.IsNullOrWhiteSpace(file.name) || string.IsNullOrWhiteSpace(file.url))
                    throw new InvalidOperationException("Manifest file entry is missing name or url.");
                var targetPath = GetSafeTargetPath(targetDirectory, UnityTransferManifestValidator.NormalizeRelativePath(file.name));
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                if (File.Exists(targetPath) && HashMatches(targetPath, file.sha256)) { downloaded.Add(targetPath); continue; }
                using (var request = UnityWebRequest.Get(file.url))
                {
                    await SeeleApiClient.SendAsync(request, CancellationToken.None, $"legacy file {Path.GetFileName(file.name)}");
                    File.WriteAllBytes(targetPath, request.downloadHandler.data);
                }
                if (!HashMatches(targetPath, file.sha256)) { File.Delete(targetPath); throw new InvalidOperationException($"SHA-256 mismatch for {file.name}."); }
                downloaded.Add(targetPath);
            }
            return downloaded;
        }

        private static async Task DownloadVerifiedFileAsync(UnityTransferFile file, string targetPath,
            UnityTransferDownloadOptions options, CancellationToken cancellationToken)
        {
            var tempPath = targetPath + ".download";
            if (File.Exists(tempPath)) File.Delete(tempPath);
            try
            {
                using (var request = new UnityWebRequest(file.downloadUrl, "GET"))
                {
                    request.downloadHandler = new DownloadHandlerFile(tempPath, true);
                    var operation = request.SendWebRequest();
                    var deadline = DateTime.UtcNow + options.perFileTimeout;
                    while (!operation.isDone)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            request.Abort();
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        var received = (long)request.downloadedBytes;
                        if (received > options.maxSingleFileBytes || (file.sizeBytes > 0 && received > file.sizeBytes))
                        {
                            request.Abort();
                            throw new InvalidOperationException($"Download size limit exceeded for payload {file.path}.");
                        }
                        if (DateTime.UtcNow >= deadline)
                        {
                            request.Abort();
                            throw new TimeoutException($"Download timed out for payload {file.path}.");
                        }
                        await Task.Delay(50, cancellationToken);
                    }
                    if (request.responseCode == 401 || request.responseCode == 403)
                        throw new InvalidOperationException(
                            $"Download URL was rejected or expired for payload {file.path}; create a new transfer to obtain a fresh URL.");
                    SeeleApiClient.EnsureSuccess(request, $"payload {file.path}");
                }

                if (!FileMatches(tempPath, file.sizeBytes, file.sha256))
                    throw new InvalidOperationException($"Downloaded payload verification failed for {file.path}.");
                if (File.Exists(targetPath)) File.Delete(targetPath);
                File.Move(tempPath, targetPath);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }

        private static void ValidateLimits(UnityTransferManifestV1 manifest, UnityTransferDownloadOptions options)
        {
            if (options.maxSingleFileBytes <= 0 || options.maxTotalBytes <= 0 || options.perFileTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "Download limits and timeout must be positive.");
            long declaredTotal = 0;
            foreach (var file in manifest.files)
            {
                if (file.sizeBytes > options.maxSingleFileBytes)
                    throw new InvalidOperationException($"Payload {file.path} exceeds the configured single-file limit.");
                if (file.sizeBytes > 0) declaredTotal = checked(declaredTotal + file.sizeBytes);
            }
            if (declaredTotal > options.maxTotalBytes)
                throw new InvalidOperationException("Unity transfer payload exceeds the configured total download limit.");
        }

        internal static string GetSafeTargetPath(string rootDirectory, string relativePath)
        {
            var normalized = UnityTransferManifestValidator.NormalizeRelativePath(relativePath);
            var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var target = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Payload path escapes the staging directory: {relativePath}.");
            return target;
        }

        internal static void EnsureNoReparsePoints(string rootDirectory, string targetDirectory)
        {
            var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var target = Path.GetFullPath(targetDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!target.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Target path escapes the staging root.");
            var current = root;
            CheckReparsePoint(current);
            var relative = target.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (Directory.Exists(current)) CheckReparsePoint(current);
            }
        }

        private static void CheckReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Reparse points are not allowed in Unity transfer paths: {Path.GetFileName(path)}.");
        }

        internal static bool FileMatches(string path, long expectedSize, string expectedSha256)
        {
            if (!File.Exists(path)) return false;
            if (expectedSize <= 0 && string.IsNullOrWhiteSpace(expectedSha256)) return true;
            if (expectedSize > 0 && new FileInfo(path).Length != expectedSize) return false;
            return HashMatches(path, expectedSha256);
        }

        internal static bool HashMatches(string path, string expectedSha256)
        {
            if (string.IsNullOrWhiteSpace(expectedSha256)) return true;
            using (var stream = File.OpenRead(path))
            using (var sha256 = SHA256.Create())
            {
                var actual = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
                return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
