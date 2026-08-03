using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Seele.DccBridge.Editor
{
    public sealed class UnityTransferModelImportResult
    {
        public GameObject model;
        public readonly System.Collections.Generic.List<string> extractedTextureAssetPaths =
            new System.Collections.Generic.List<string>();
        public bool extractionAttempted;
        public bool extractionSucceeded;
        public bool hadEmbeddedTextureReferences;
        public UnityTransferIssue extractionWarning;
    }

    public sealed class UnityTransferEmbeddedMaterialResult
    {
        public GameObject model;
        public readonly List<string> importedFiles = new List<string>();
        public readonly List<UnityTransferIssue> warnings = new List<UnityTransferIssue>();
    }

    public sealed class AssetImporter
    {
        public GameObject ImportModel(string absoluteModelPath)
        {
            return ImportModel(absoluteModelPath, 1f);
        }

        public GameObject ImportModel(string absoluteModelPath, float unitScaleMeters)
        {
            return ImportModelAndExtractTextures(absoluteModelPath, unitScaleMeters, null).model;
        }

        public UnityTransferModelImportResult ImportModelAndExtractTextures(
            string absoluteModelPath, float unitScaleMeters, string extractionDirectory)
        {
            if (string.IsNullOrWhiteSpace(absoluteModelPath) || !File.Exists(absoluteModelPath))
            {
                throw new FileNotFoundException("FBX file was not found.", absoluteModelPath);
            }

            var assetPath = ToUnityAssetPath(absoluteModelPath);
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var importer = UnityEditor.AssetImporter.GetAtPath(assetPath) as ModelImporter;
            if (importer == null)
                throw new InvalidOperationException($"Unity could not create a ModelImporter for {assetPath}.");

            if (!Mathf.Approximately(importer.globalScale, unitScaleMeters))
            {
                importer.globalScale = unitScaleMeters;
                importer.SaveAndReimport();
            }

            var result = new UnityTransferModelImportResult();
            if (!string.IsNullOrWhiteSpace(extractionDirectory))
            {
                Directory.CreateDirectory(extractionDirectory);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var extractionAssetPath = ToUnityAssetPath(extractionDirectory);
                try
                {
                    result.extractionAttempted = true;
                    result.hadEmbeddedTextureReferences = HasEmbeddedTextureReferences(assetPath);
                    result.extractionSucceeded = importer.ExtractTextures(extractionAssetPath);
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    importer = UnityEditor.AssetImporter.GetAtPath(assetPath) as ModelImporter;
                    if (importer == null)
                        throw new InvalidOperationException($"ModelImporter became unavailable after texture extraction for {assetPath}.");
                    importer.SaveAndReimport();
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    if (Directory.Exists(extractionDirectory))
                    {
                        foreach (var file in Directory.GetFiles(extractionDirectory, "*", SearchOption.AllDirectories))
                        {
                            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                            var extractedAssetPath = ToUnityAssetPath(file);
                            if (AssetDatabase.LoadAssetAtPath<Texture2D>(extractedAssetPath) != null)
                                result.extractedTextureAssetPaths.Add(extractedAssetPath);
                        }
                    }

                    if (EmbeddedTextureExtractionNeedsWarning(result.hadEmbeddedTextureReferences,
                        result.extractionSucceeded, result.extractedTextureAssetPaths.Count))
                    {
                        result.extractionWarning = UnityTransferIssue.Create("EMBEDDED_TEXTURE_EXTRACTION_FAILED",
                            "The FBX referenced embedded textures, but Unity did not successfully extract them.",
                            result.extractionSucceeded ? "no_texture_assets_created" : "extract_textures_returned_false");
                    }
                }
                catch (Exception exception)
                {
                    result.extractionWarning = UnityTransferIssue.Create("EMBEDDED_TEXTURE_EXTRACTION_FAILED",
                        "Unity could not extract embedded FBX textures; the imported model may render without textures.",
                        exception.GetType().Name);
                }
            }

            result.model = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (result.model == null)
            {
                throw new InvalidOperationException($"Unity could not import FBX at {assetPath}.");
            }

            return result;
        }

        internal static bool EmbeddedTextureExtractionNeedsWarning(
            bool hadEmbeddedTextureReferences, bool extractionSucceeded, int extractedTextureCount)
        {
            return hadEmbeddedTextureReferences && (!extractionSucceeded || extractedTextureCount <= 0);
        }

        private static bool HasEmbeddedTextureReferences(string modelAssetPath)
        {
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(modelAssetPath))
            {
                var material = asset as Material;
                if (material == null) continue;
                foreach (var propertyName in material.GetTexturePropertyNames())
                {
                    var texture = material.GetTexture(propertyName);
                    if (texture != null && string.Equals(
                        AssetDatabase.GetAssetPath(texture), modelAssetPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        public UnityTransferEmbeddedMaterialResult ExternalizeEmbeddedMaterials(
            string absoluteModelPath, string materialsDirectory, ISet<string> manifestMaterialNames)
        {
            if (string.IsNullOrWhiteSpace(absoluteModelPath) || !File.Exists(absoluteModelPath))
                throw new FileNotFoundException("FBX file was not found.", absoluteModelPath);

            var modelAssetPath = ToUnityAssetPath(absoluteModelPath);
            var importer = UnityEditor.AssetImporter.GetAtPath(modelAssetPath) as ModelImporter;
            if (importer == null)
                throw new InvalidOperationException($"Unity could not create a ModelImporter for {modelAssetPath}.");

            if (importer.materialImportMode == ModelImporterMaterialImportMode.None)
            {
                importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
                importer.SaveAndReimport();
                importer = UnityEditor.AssetImporter.GetAtPath(modelAssetPath) as ModelImporter;
                if (importer == null)
                    throw new InvalidOperationException($"ModelImporter became unavailable while enabling materials for {modelAssetPath}.");
            }

            Directory.CreateDirectory(materialsDirectory);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var result = new UnityTransferEmbeddedMaterialResult();
            var processedNames = new HashSet<string>(StringComparer.Ordinal);
            var embeddedMaterials = AssetDatabase.LoadAllAssetsAtPath(modelAssetPath).OfType<Material>().ToList();
            foreach (var embeddedMaterial in embeddedMaterials)
            {
                if (!ShouldUseEmbeddedMaterialFallback(embeddedMaterial.name, manifestMaterialNames)) continue;
                if (!processedNames.Add(embeddedMaterial.name))
                {
                    result.warnings.Add(UnityTransferIssue.Create("FBX_MATERIAL_NAME_AMBIGUOUS",
                        "Multiple embedded FBX materials share the same name; only the first material was remapped.",
                        embeddedMaterial.name));
                    continue;
                }

                var materialPath = Path.Combine(materialsDirectory,
                    UnityTransferManifestValidator.GetStableMaterialFileName(embeddedMaterial.name));
                var materialAssetPath = ToUnityAssetPath(materialPath);
                var externalMaterial = new Material(embeddedMaterial) { name = embeddedMaterial.name };
                if (AssetDatabase.LoadMainAssetAtPath(materialAssetPath) != null)
                    AssetDatabase.DeleteAsset(materialAssetPath);
                AssetDatabase.CreateAsset(externalMaterial, materialAssetPath);

                var sourceIdentifier = new UnityEditor.AssetImporter.SourceAssetIdentifier(embeddedMaterial);
                importer.AddRemap(sourceIdentifier, externalMaterial);
                result.importedFiles.Add(materialAssetPath);
            }

            if (result.importedFiles.Count > 0)
            {
                AssetDatabase.SaveAssets();
                importer.SaveAndReimport();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            }

            result.model = AssetDatabase.LoadAssetAtPath<GameObject>(modelAssetPath);
            if (result.model == null)
                throw new InvalidOperationException($"Unity could not reload FBX after material remapping at {modelAssetPath}.");
            return result;
        }

        internal static bool ShouldUseEmbeddedMaterialFallback(string materialName, ISet<string> manifestMaterialNames)
        {
            return !string.IsNullOrWhiteSpace(materialName) &&
                (manifestMaterialNames == null || !manifestMaterialNames.Contains(materialName));
        }

        public Texture2D ImportTexture(string absoluteTexturePath, bool srgb, bool normalMap, bool flipGreenChannel)
        {
            var assetPath = ToUnityAssetPath(absoluteTexturePath);
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            var importer = UnityEditor.AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (importer == null)
            {
                throw new InvalidOperationException($"Unity could not create a texture importer for {assetPath}.");
            }

            importer.sRGBTexture = srgb;
            importer.textureType = normalMap ? TextureImporterType.NormalMap : TextureImporterType.Default;
#if UNITY_2021_2_OR_NEWER
            importer.flipGreenChannel = normalMap && flipGreenChannel;
#endif
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
        }

        public static string ToUnityAssetPath(string absolutePath)
        {
            var normalized = absolutePath.Replace('\\', '/');
            var assets = Application.dataPath.Replace('\\', '/');

            if (!normalized.Equals(assets, StringComparison.OrdinalIgnoreCase) &&
                !normalized.StartsWith(assets + "/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Path must be inside this Unity project's Assets folder: {absolutePath}");
            }

            return "Assets" + normalized.Substring(assets.Length);
        }
    }
}
