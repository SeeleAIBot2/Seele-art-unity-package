using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seele.DccBridge.Editor
{
    public sealed class PrefabBuilder
    {
        public string CreatePrefab(GameObject modelAsset, string targetDirectory, string prefabName)
        {
            return CreatePrefabWithMaterialNameMatching(modelAsset, targetDirectory, prefabName,
                new Dictionary<string, Material>(), new List<UnityTransferIssue>());
        }

        public string CreatePrefabWithMaterialNameMatching(GameObject modelAsset, string targetDirectory, string prefabName,
            IReadOnlyDictionary<string, Material> materials, IList<UnityTransferIssue> issues)
        {
            if (modelAsset == null) throw new ArgumentNullException(nameof(modelAsset));
            var instance = PrefabUtility.InstantiatePrefab(modelAsset) as GameObject;
            if (instance == null) instance = UnityEngine.Object.Instantiate(modelAsset);
            try
            {
                ApplyMaterialsByExactSlotName(instance, materials, issues);
                var safeName = SanitizeFileName(prefabName);
                var prefabPath = Path.Combine(targetDirectory, safeName + ".prefab");
                var assetPath = AssetImporter.ToUnityAssetPath(prefabPath);
                var saved = PrefabUtility.SaveAsPrefabAsset(instance, assetPath, out var success);
                if (!success || saved == null || AssetDatabase.LoadAssetAtPath<GameObject>(assetPath) == null)
                    throw new InvalidOperationException($"Unity failed to save prefab {assetPath}.");
                return assetPath;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        public static bool PrefabHasMainTexture(string prefabAssetPath)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabAssetPath);
            if (prefab == null) return false;
            foreach (var renderer in prefab.GetComponentsInChildren<Renderer>(true))
            foreach (var material in renderer.sharedMaterials)
            {
                if (material == null) continue;
                if (material.mainTexture != null) return true;
                foreach (var property in new[] { "_MainTex", "_BaseMap", "_BaseColorMap", "_UnlitColorMap" })
                    if (material.HasProperty(property) && material.GetTexture(property) != null) return true;
            }
            return false;
        }

        public static GameObject InstantiatePrefabInCurrentScene(string prefabAssetPath)
        {
            if (string.IsNullOrWhiteSpace(prefabAssetPath))
                throw new ArgumentException("Prefab asset path is required.", nameof(prefabAssetPath));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabAssetPath);
            if (prefab == null)
                throw new InvalidOperationException($"Imported prefab was not found at {prefabAssetPath}.");

            var activeScene = SceneManager.GetActiveScene();
            if (!activeScene.IsValid() || !activeScene.isLoaded)
                throw new InvalidOperationException("There is no loaded active scene for the imported prefab.");

            var instance = PrefabUtility.InstantiatePrefab(prefab, activeScene) as GameObject;
            if (instance == null)
                throw new InvalidOperationException($"Unity could not instantiate prefab {prefabAssetPath} in the current scene.");

            Undo.RegisterCreatedObjectUndo(instance, "Import Seele Prefab");
            Selection.activeGameObject = instance;
            EditorGUIUtility.PingObject(instance);
            EditorSceneManager.MarkSceneDirty(instance.scene);
            return instance;
        }

        private static void ApplyMaterialsByExactSlotName(GameObject instance,
            IReadOnlyDictionary<string, Material> materials, IList<UnityTransferIssue> issues)
        {
            if (materials == null || materials.Count == 0) return;
            var renderers = instance.GetComponentsInChildren<Renderer>(true);
            foreach (var pair in materials)
            {
                if (string.Equals(pair.Key, "Default", StringComparison.Ordinal))
                {
                    issues?.Add(UnityTransferIssue.Create("MATERIAL_SLOT_IDENTITY_REQUIRED",
                        "The manifest material name 'Default' is not a stable FBX slot identity; binding was skipped.", pair.Key));
                    continue;
                }
                var matches = new List<Tuple<Renderer, int>>();
                foreach (var renderer in renderers)
                {
                    var slots = renderer.sharedMaterials;
                    for (var index = 0; index < slots.Length; index++)
                    {
                        if (slots[index] != null && string.Equals(slots[index].name, pair.Key, StringComparison.Ordinal))
                            matches.Add(Tuple.Create(renderer, index));
                    }
                }

                if (matches.Count != 1)
                {
                    var code = matches.Count == 0 ? "MATERIAL_SLOT_NOT_FOUND" : "MATERIAL_SLOT_AMBIGUOUS";
                    issues?.Add(UnityTransferIssue.Create(code,
                        matches.Count == 0 ? "No FBX material slot matched the manifest material name." : "Multiple FBX material slots matched the manifest material name.",
                        pair.Key));
                    continue;
                }

                var match = matches.Single();
                var rendererMaterials = match.Item1.sharedMaterials;
                rendererMaterials[match.Item2] = pair.Value;
                match.Item1.sharedMaterials = rendererMaterials;
            }
        }

        private static string SanitizeFileName(string value)
        {
            var name = string.IsNullOrWhiteSpace(value) ? "SeeleAsset" : value.Trim();
            if (name.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - ".prefab".Length);
            foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
            return name.Replace('/', '_').Replace('\\', '_');
        }
    }
}
