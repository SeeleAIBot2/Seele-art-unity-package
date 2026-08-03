using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Seele.DccBridge.Editor
{
    public sealed class SeeleBridgeWindow : EditorWindow
    {
        private const string ImportedAssetsRoot = "Assets/Seele";
        private static string lastStatus = "Waiting for an import from Seele Web.";

        private bool isImporting;
        private CancellationTokenSource importCancellation;

        [MenuItem("Seele/Bridge", priority = 10)]
        public static void Open()
        {
            var window = GetWindow<SeeleBridgeWindow>("Seele Art Unity");
            window.minSize = new Vector2(420f, 250f);
        }

        internal static void ImportTransferManifestJson(string manifestJson)
        {
            if (string.IsNullOrWhiteSpace(manifestJson))
                throw new ArgumentException("Manifest JSON is required.", nameof(manifestJson));
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(manifestJson);
            UnityTransferManifestValidator.Validate(manifest);
            var window = GetWindow<SeeleBridgeWindow>("Seele Art Unity");
            window.Repaint();
            _ = window.ImportTransferManifestAsync(manifest);
        }

        internal static void ImportTransferTaskJson(string taskJson)
        {
            var task = ParseTransferTaskJson(taskJson);
            var window = GetWindow<SeeleBridgeWindow>("Seele Art Unity");
            window.Repaint();
            _ = window.ImportTransferManifestAsync(task.manifest);
        }

        internal static WorkspaceUnityTransferData ParseTransferTaskJson(string taskJson)
        {
            if (string.IsNullOrWhiteSpace(taskJson))
                throw new ArgumentException("Transfer task JSON is required.", nameof(taskJson));

            WorkspaceUnityTransferEnvelope envelope;
            try { envelope = JsonUtility.FromJson<WorkspaceUnityTransferEnvelope>(taskJson); }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Transfer task JSON is invalid.", exception);
            }

            if (envelope == null || !envelope.ok || envelope.data == null)
                throw new InvalidOperationException("Transfer task envelope must contain ok=true and data.");
            if (!string.Equals(envelope.data.status, WorkspaceUnityTransferStatus.Ready, StringComparison.Ordinal))
                throw new InvalidOperationException("Transfer task must be READY.");
            if (envelope.data.manifest == null)
                throw new InvalidOperationException("Transfer task manifest is missing.");

            SeeleApiClient.ValidateEnvelopeConsistency(envelope.data);
            UnityTransferManifestValidator.Validate(envelope.data.manifest);
            return envelope.data;
        }

        internal async Task<UnityTransferImportResult> ImportTransferManifestAsync(UnityTransferManifestV1 manifest)
        {
            if (isImporting)
            {
                SetStatus("An import is already running.");
                throw new InvalidOperationException("Import already running.");
            }

            isImporting = true;
            importCancellation = new CancellationTokenSource();
            try
            {
                SetStatus($"Importing transfer {manifest.transferId}...");
                var result = await new UnityTransferImporter().ImportAsync(manifest, importCancellation.Token);
                if (!string.Equals(result.status, UnityTransferImportStatus.Failed, StringComparison.Ordinal))
                {
                    try
                    {
                        var sceneInstance = PrefabBuilder.InstantiatePrefabInCurrentScene(result.importedPrefabPath);
                        SetStatus($"{DescribeImportResult(result)} Added {sceneInstance.name} to the current scene.");
                    }
                    catch (Exception exception)
                    {
                        result.warnings.Add(UnityTransferIssue.Create("PREFAB_SCENE_LOAD_FAILED",
                            "The asset was imported, but its prefab could not be added to the current scene.",
                            exception.Message));
                        Debug.LogWarning($"[Seele Art Unity] Could not add imported prefab to the scene: {exception.Message}");
                        SetStatus($"{DescribeImportResult(result)} Scene warning: the prefab could not be added to the current scene.");
                    }
                }
                else
                {
                    SetStatus(DescribeImportResult(result));
                }
                return result;
            }
            catch (OperationCanceledException)
            {
                SetStatus("Import cancelled.");
                throw;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                SetStatus($"Import failed: {exception.Message}");
                throw;
            }
            finally
            {
                isImporting = false;
                importCancellation.Dispose();
                importCancellation = null;
                Repaint();
            }
        }

        private void OnDisable()
        {
            importCancellation?.Cancel();
        }

        private void OnGUI()
        {
            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("Seele Art Unity", EditorStyles.boldLabel);
            EditorGUILayout.Space(4f);

            if (UnityBridgeServer.IsRunning)
            {
                EditorGUILayout.HelpBox(
                    $"Ready to receive imports from Seele Web on 127.0.0.1:{UnityBridgeServer.BridgePort}.",
                    MessageType.Info);
            }
            else
            {
                EditorGUILayout.HelpBox(
                    $"The Unity bridge is unavailable. Check whether port {UnityBridgeServer.BridgePort} is already in use, then reload the project.",
                    MessageType.Error);
            }

            EditorGUILayout.Space(4f);
            EditorGUILayout.HelpBox(
                "To import an asset, keep this Unity project open and click Import to Unity on the Seele Web page.",
                MessageType.None);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("Import Status", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(lastStatus, StatusMessageType(lastStatus));

            if (isImporting && GUILayout.Button("Cancel Import"))
                importCancellation?.Cancel();

            using (new EditorGUI.DisabledScope(!AssetDatabase.IsValidFolder(ImportedAssetsRoot)))
            {
                if (GUILayout.Button("Open Imported Assets")) OpenImportedAssets();
            }
        }

        private static void OpenImportedAssets()
        {
            var folder = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(ImportedAssetsRoot);
            if (folder == null) return;
            Selection.activeObject = folder;
            EditorGUIUtility.PingObject(folder);
        }

        private static MessageType StatusMessageType(string value)
        {
            if (value.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0) return MessageType.Error;
            if (value.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0) return MessageType.Warning;
            return MessageType.Info;
        }

        private static string DescribeImportResult(UnityTransferImportResult result)
        {
            if (result == null) return "Import FAILED: no result was returned.";
            if (string.Equals(result.status, UnityTransferImportStatus.Failed, StringComparison.Ordinal) &&
                result.errors.Count > 0)
                return $"Import {result.status}: {result.errors[0].message}";
            return $"Import {result.status}: {result.importedAssetPath}";
        }

        private void SetStatus(string value)
        {
            lastStatus = value;
            Repaint();
            Debug.Log($"[Seele Art Unity] {value}");
        }
    }
}
