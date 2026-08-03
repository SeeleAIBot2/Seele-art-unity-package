using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Seele.DccBridge.Editor
{
    [Serializable]
    internal sealed class UnityTransferImportMarker
    {
        public string version = UnityTransferContract.Version;
        public long assetId;
        public string transferId;
        public string state;
    }

    [InitializeOnLoad]
    internal static class EditorMainThreadGuard
    {
        private static readonly int MainThreadId;
        static EditorMainThreadGuard() { MainThreadId = Thread.CurrentThread.ManagedThreadId; }
        public static void AssertMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId)
                throw new InvalidOperationException("Unity asset import must run on the Editor main thread.");
        }
    }

    public sealed class UnityTransferImportResult
    {
        public string status;
        public string importedAssetPath;
        public string importedPrefabPath;
        public readonly List<string> importedFiles = new List<string>();
        public readonly List<UnityTransferIssue> warnings = new List<UnityTransferIssue>();
        public readonly List<UnityTransferIssue> errors = new List<UnityTransferIssue>();
    }

    public static class UnityTransferImportStatus
    {
        public const string Success = "SUCCESS";
        public const string SuccessWithTextureWarning = "SUCCESS_WITH_TEXTURE_WARNING";
        public const string Failed = "FAILED";
    }

    public sealed class UnityTransferImporter
    {
        public Task<UnityTransferImportResult> ImportAsync(WorkspaceUnityTransferData task, CancellationToken cancellationToken)
        {
            SeeleApiClient.ValidateEnvelopeConsistency(task);
            if (task.manifest == null) throw new InvalidOperationException("Transfer manifest is missing.");
            if (!string.Equals(task.transferId, task.manifest.transferId, StringComparison.Ordinal) ||
                (task.assetId > 0 && task.manifest.assetId > 0 && task.assetId != task.manifest.assetId))
                throw new InvalidOperationException("Transfer manifest identity mismatch.");
            return ImportAsync(task.manifest, cancellationToken);
        }

        public Task<UnityTransferImportResult> ImportAsync(UnityTransferManifestV1 manifest)
        {
            return ImportAsync(manifest, CancellationToken.None);
        }

        public async Task<UnityTransferImportResult> ImportAsync(UnityTransferManifestV1 manifest, CancellationToken cancellationToken)
        {
            EditorMainThreadGuard.AssertMainThread();
            UnityTransferManifestValidator.Validate(manifest);
            EnsureNotExpired(manifest);
            var paths = UnityTransferImportPaths.Create(manifest);

            if (IsCompletedTransfer(paths.targetAssetPath, manifest))
                return new UnityTransferImportResult
                {
                    status = UnityTransferImportStatus.Success,
                    importedAssetPath = paths.targetAssetPath,
                    importedPrefabPath = FindPrefabPath(paths.targetAssetPath),
                };

            PrepareStaging(paths, manifest);
            var committed = false;
            var result = new UnityTransferImportResult
            {
                status = UnityTransferImportStatus.Success,
                importedAssetPath = paths.targetAssetPath,
            };
            try
            {
                var downloader = new AssetDownloader();
                var downloaded = await downloader.DownloadFilesAsync(manifest, paths.stagingDirectory, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                EditorMainThreadGuard.AssertMainThread();

                // Standalone textures must exist in the AssetDatabase before Unity imports the
                // FBX, otherwise its material remapping can settle on an avoidable white model.
                foreach (var textureFile in downloaded.Where(file =>
                    string.Equals(file.descriptor.kind, UnityTransferFileKind.Texture, StringComparison.Ordinal)))
                    AssetDatabase.ImportAsset(textureFile.assetPath,
                        ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                var filesById = downloaded.ToDictionary(file => file.descriptor.id, StringComparer.Ordinal);
                var modelFile = downloaded.Single(file => UnityTransferManifestValidator.IsFbxKind(file.descriptor.kind));
                var embeddedTexturesDirectory = Path.Combine(paths.stagingDirectory, "Textures", "Embedded");
                var modelResult = new AssetImporter().ImportModelAndExtractTextures(
                    modelFile.absolutePath, manifest.unitScaleMeters, embeddedTexturesDirectory);
                if (modelResult.extractionWarning != null) result.warnings.Add(modelResult.extractionWarning);

                var materialResult = new UnityTransferMaterialBuilder().Build(manifest, filesById, paths.stagingDirectory);
                result.warnings.AddRange(materialResult.warnings);
                var fallbackMaterialResult = new AssetImporter().ExternalizeEmbeddedMaterials(
                    modelFile.absolutePath,
                    Path.Combine(paths.stagingDirectory, "Materials"),
                    new HashSet<string>(materialResult.materials.Keys, StringComparer.Ordinal));
                result.warnings.AddRange(fallbackMaterialResult.warnings);
                var bindingIssues = new List<UnityTransferIssue>();
                var prefabIdentity = manifest.assetId > 0 ? manifest.assetId.ToString() : "Transfer_" + UnityTransferImportPaths.StableKey(manifest.transferId);
                var prefabName = $"SeeleAsset_{prefabIdentity}.prefab";
                var prefabPath = new PrefabBuilder().CreatePrefabWithMaterialNameMatching(
                    fallbackMaterialResult.model, paths.stagingDirectory, prefabName, materialResult.materials, bindingIssues);
                result.warnings.AddRange(bindingIssues);

                var texturePayloadExpected = manifest.files.Any(file =>
                    string.Equals(file.kind, UnityTransferFileKind.Texture, StringComparison.Ordinal)) ||
                    modelResult.extractedTextureAssetPaths.Count > 0;
                if (texturePayloadExpected && !PrefabBuilder.PrefabHasMainTexture(prefabPath))
                    result.warnings.Add(UnityTransferIssue.Create("TEXTURE_NOT_BOUND",
                        "Texture files were imported, but no Renderer material on the saved prefab has a main/base texture."));

                if (result.warnings.Count > 0)
                    result.status = UnityTransferImportStatus.SuccessWithTextureWarning;

                WriteMarker(paths.stagingDirectory, manifest, "COMPLETED");
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                CommitStaging(paths, manifest);
                committed = true;

                result.importedFiles.AddRange(downloaded.Select(file => MoveAssetPath(file.assetPath, paths.stagingAssetPath, paths.targetAssetPath)));
                result.importedFiles.AddRange(materialResult.importedFiles.Select(path => MoveAssetPath(path, paths.stagingAssetPath, paths.targetAssetPath)));
                result.importedFiles.AddRange(fallbackMaterialResult.importedFiles.Select(path =>
                    MoveAssetPath(path, paths.stagingAssetPath, paths.targetAssetPath)));
                result.importedFiles.AddRange(modelResult.extractedTextureAssetPaths.Select(path =>
                    MoveAssetPath(path, paths.stagingAssetPath, paths.targetAssetPath)));
                result.importedPrefabPath = MoveAssetPath(prefabPath, paths.stagingAssetPath, paths.targetAssetPath);
                result.importedFiles.Add(result.importedPrefabPath);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                return result;
            }
            catch (OperationCanceledException)
            {
                if (!committed)
                {
                    CleanupOwnedFolder(paths.stagingAssetPath, manifest.assetId, manifest.transferId);
                    RestoreBackupIfNeeded(paths, manifest);
                }
                throw;
            }
            catch (Exception exception)
            {
                if (!committed)
                {
                    CleanupOwnedFolder(paths.stagingAssetPath, manifest.assetId, manifest.transferId);
                    RestoreBackupIfNeeded(paths, manifest);
                }
                result.status = UnityTransferImportStatus.Failed;
                result.errors.Add(UnityTransferIssue.Create("IMPORT_FAILED", exception.Message));
                return result;
            }
        }

        private static void PrepareStaging(UnityTransferImportPaths paths, UnityTransferManifestV1 manifest)
        {
            RestoreBackupIfNeeded(paths, manifest);
            if (Directory.Exists(paths.stagingDirectory))
            {
                if (!MarkerMatches(paths.stagingDirectory, manifest.assetId, manifest.transferId))
                    throw new IOException("Staging folder exists but is not owned by this transfer.");
                if (!AssetDatabase.DeleteAsset(paths.stagingAssetPath) && Directory.Exists(paths.stagingDirectory))
                    throw new IOException("Could not clean the previous staging folder.");
            }
            Directory.CreateDirectory(paths.stagingDirectory);
            WriteMarker(paths.stagingDirectory, manifest, "IN_PROGRESS");
        }

        private static void CommitStaging(UnityTransferImportPaths paths, UnityTransferManifestV1 manifest)
        {
            var targetExists = Directory.Exists(paths.targetDirectory);
            if (targetExists && !MarkerMatches(paths.targetDirectory, manifest.assetId, OwnershipTransferId(manifest)))
                throw new IOException("Target folder exists but is not owned by Seele Art Unity for this asset.");

            var movedTargetToBackup = false;
            var movedStagingToTarget = false;
            try
            {
                if (targetExists)
                {
                    if (Directory.Exists(paths.backupDirectory))
                        throw new IOException("Backup folder already exists; refusing an unsafe replace.");
                    MoveAssetOrThrow(paths.targetAssetPath, paths.backupAssetPath);
                    movedTargetToBackup = true;
                }
                MoveAssetOrThrow(paths.stagingAssetPath, paths.targetAssetPath);
                movedStagingToTarget = true;
                if (movedTargetToBackup && !AssetDatabase.DeleteAsset(paths.backupAssetPath))
                    Debug.LogWarning("[Seele Art Unity] Import committed, but the previous backup could not be removed.");
            }
            catch
            {
                if (movedStagingToTarget && Directory.Exists(paths.targetDirectory)) AssetDatabase.DeleteAsset(paths.targetAssetPath);
                if (movedTargetToBackup && Directory.Exists(paths.backupDirectory) && !Directory.Exists(paths.targetDirectory))
                    MoveAssetOrThrow(paths.backupAssetPath, paths.targetAssetPath);
                throw;
            }
        }

        private static void RestoreBackupIfNeeded(UnityTransferImportPaths paths, UnityTransferManifestV1 manifest)
        {
            if (!Directory.Exists(paths.backupDirectory)) return;
            if (Directory.Exists(paths.targetDirectory))
                throw new IOException("Both target and backup folders exist; manual recovery is required.");
            if (!MarkerMatches(paths.backupDirectory, manifest.assetId, OwnershipTransferId(manifest)))
                throw new IOException("Backup folder ownership could not be verified.");
            MoveAssetOrThrow(paths.backupAssetPath, paths.targetAssetPath);
        }

        private static void CleanupOwnedFolder(string assetPath, long assetId, string transferId)
        {
            var absolute = UnityTransferImportPaths.ToAbsolutePath(assetPath);
            if (Directory.Exists(absolute) && MarkerMatches(absolute, assetId, transferId)) AssetDatabase.DeleteAsset(assetPath);
        }

        private static bool IsCompletedTransfer(string targetAssetPath, UnityTransferManifestV1 manifest)
        {
            var directory = UnityTransferImportPaths.ToAbsolutePath(targetAssetPath);
            var marker = ReadMarker(directory);
            return marker != null && string.Equals(marker.version, UnityTransferContract.Version, StringComparison.Ordinal) && marker.assetId == manifest.assetId &&
                string.Equals(marker.transferId, manifest.transferId, StringComparison.Ordinal) &&
                string.Equals(marker.state, "COMPLETED", StringComparison.Ordinal);
        }

        private static bool MarkerMatches(string directory, long assetId, string transferId)
        {
            var marker = ReadMarker(directory);
            return marker != null && string.Equals(marker.version, UnityTransferContract.Version, StringComparison.Ordinal) &&
                marker.assetId == assetId &&
                (string.IsNullOrEmpty(transferId) || string.Equals(marker.transferId, transferId, StringComparison.Ordinal));
        }

        private static string OwnershipTransferId(UnityTransferManifestV1 manifest)
        {
            return manifest.assetId > 0 ? null : manifest.transferId;
        }

        private static UnityTransferImportMarker ReadMarker(string directory)
        {
            var path = Path.Combine(directory, UnityTransferImportPaths.MarkerFileName);
            if (!File.Exists(path)) return null;
            try { return JsonUtility.FromJson<UnityTransferImportMarker>(File.ReadAllText(path)); }
            catch { return null; }
        }

        private static void WriteMarker(string directory, UnityTransferManifestV1 manifest, string state)
        {
            var marker = new UnityTransferImportMarker
            {
                assetId = manifest.assetId,
                transferId = manifest.transferId,
                state = state,
            };
            File.WriteAllText(Path.Combine(directory, UnityTransferImportPaths.MarkerFileName), JsonUtility.ToJson(marker, true));
        }

        private static void MoveAssetOrThrow(string from, string to)
        {
            var error = AssetDatabase.MoveAsset(from, to);
            if (!string.IsNullOrEmpty(error)) throw new IOException($"Unity could not move an import folder: {error}");
        }

        private static string MoveAssetPath(string path, string oldRoot, string newRoot)
        {
            return path.StartsWith(oldRoot + "/", StringComparison.OrdinalIgnoreCase) ? newRoot + path.Substring(oldRoot.Length) : path;
        }

        private static string FindPrefabPath(string rootAssetPath)
        {
            var prefabGuids = AssetDatabase.FindAssets("t:Prefab", new[] { rootAssetPath });
            return prefabGuids.Length == 0 ? null : AssetDatabase.GUIDToAssetPath(prefabGuids[0]);
        }

        private static void EnsureNotExpired(UnityTransferManifestV1 manifest)
        {
            if (!string.IsNullOrWhiteSpace(manifest.expiresAt) &&
                DateTimeOffset.TryParse(manifest.expiresAt, out var expires) && expires <= DateTimeOffset.UtcNow.AddMinutes(1))
                throw new InvalidOperationException("Unity transfer manifest is expired or too close to expiry; create a new transfer to obtain fresh download URLs.");
        }
    }

    internal sealed class UnityTransferImportPaths
    {
        internal const string MarkerFileName = "SeeleTransfer.json";
        public string targetAssetPath;
        public string stagingAssetPath;
        public string backupAssetPath;
        public string targetDirectory;
        public string stagingDirectory;
        public string backupDirectory;

        public static UnityTransferImportPaths Create(UnityTransferManifestV1 manifest)
        {
            var transferKey = StableKey(manifest.transferId);
            var identity = manifest.assetId > 0 ? manifest.assetId.ToString() : "Transfer_" + transferKey;
            var target = $"Assets/Seele/{identity}";
            var staging = $"Assets/Seele/__staging_{identity}_{transferKey}";
            var backup = $"Assets/Seele/__backup_{identity}_{transferKey}";
            return new UnityTransferImportPaths
            {
                targetAssetPath = target,
                stagingAssetPath = staging,
                backupAssetPath = backup,
                targetDirectory = ToAbsolutePath(target),
                stagingDirectory = ToAbsolutePath(staging),
                backupDirectory = ToAbsolutePath(backup),
            };
        }

        public static string ToAbsolutePath(string assetPath)
        {
            var normalized = assetPath.Replace('\\', '/');
            if (!normalized.StartsWith("Assets/Seele/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unity transfer paths must stay inside Assets/Seele/.");
            var projectRoot = Directory.GetParent(Application.dataPath)?.FullName;
            if (string.IsNullOrEmpty(projectRoot)) throw new InvalidOperationException("Unity project root could not be resolved.");
            var absolute = Path.GetFullPath(Path.Combine(projectRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
            var assetsRoot = Path.GetFullPath(Application.dataPath);
            if (!absolute.StartsWith(assetsRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unity transfer path escapes Assets/.");
            var seeleRoot = Path.Combine(assetsRoot, "Seele");
            Directory.CreateDirectory(seeleRoot);
            AssetDownloader.EnsureNoReparsePoints(assetsRoot, seeleRoot);
            return absolute;
        }

        internal static string StableKey(string value)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (var character in value ?? string.Empty) { hash ^= character; hash *= 16777619; }
                return hash.ToString("x8");
            }
        }
    }
}
