using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Seele.DccBridge.Editor
{
    internal enum SeeleRenderPipeline { BuiltIn, Urp, Hdrp }

    public sealed class UnityTransferMaterialBuildResult
    {
        public readonly Dictionary<string, Material> materials = new Dictionary<string, Material>(StringComparer.Ordinal);
        public readonly List<string> importedFiles = new List<string>();
        public readonly List<UnityTransferIssue> warnings = new List<UnityTransferIssue>();
    }

    internal interface IUnityMaterialAdapter
    {
        bool IsHdrp { get; }
        Shader FindShader(bool unlit);
        string BaseMapProperty(bool unlit);
        string NormalMapProperty { get; }
        string PackedMapProperty { get; }
        string EmissionMapProperty { get; }
        void EnableNormal(Material material);
        void EnablePacked(Material material);
        void EnableEmission(Material material);
    }

    internal sealed class BuiltInMaterialAdapter : IUnityMaterialAdapter
    {
        public bool IsHdrp => false;
        public Shader FindShader(bool unlit) => Shader.Find(unlit ? "Unlit/Texture" : "Standard");
        public string BaseMapProperty(bool unlit) => "_MainTex";
        public string NormalMapProperty => "_BumpMap";
        public string PackedMapProperty => "_MetallicGlossMap";
        public string EmissionMapProperty => "_EmissionMap";
        public void EnableNormal(Material material) => material.EnableKeyword("_NORMALMAP");
        public void EnablePacked(Material material) => material.EnableKeyword("_METALLICGLOSSMAP");
        public void EnableEmission(Material material) { material.EnableKeyword("_EMISSION"); material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive; }
    }

    internal sealed class UrpMaterialAdapter : IUnityMaterialAdapter
    {
        public bool IsHdrp => false;
        public Shader FindShader(bool unlit) => Shader.Find(unlit ? "Universal Render Pipeline/Unlit" : "Universal Render Pipeline/Lit");
        public string BaseMapProperty(bool unlit) => "_BaseMap";
        public string NormalMapProperty => "_BumpMap";
        public string PackedMapProperty => "_MetallicGlossMap";
        public string EmissionMapProperty => "_EmissionMap";
        public void EnableNormal(Material material) => material.EnableKeyword("_NORMALMAP");
        public void EnablePacked(Material material) => material.EnableKeyword("_METALLICSPECGLOSSMAP");
        public void EnableEmission(Material material) { material.EnableKeyword("_EMISSION"); material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive; }
    }

    internal sealed class HdrpMaterialAdapter : IUnityMaterialAdapter
    {
        public bool IsHdrp => true;
        public Shader FindShader(bool unlit) => Shader.Find(unlit ? "HDRP/Unlit" : "HDRP/Lit");
        public string BaseMapProperty(bool unlit) => unlit ? "_UnlitColorMap" : "_BaseColorMap";
        public string NormalMapProperty => "_NormalMap";
        public string PackedMapProperty => "_MaskMap";
        public string EmissionMapProperty => "_EmissiveColorMap";
        public void EnableNormal(Material material) => material.EnableKeyword("_NORMALMAP_TANGENT_SPACE");
        public void EnablePacked(Material material) => material.EnableKeyword("_MASKMAP");
        public void EnableEmission(Material material) { material.EnableKeyword("_EMISSIVE_COLOR_MAP"); material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive; }
    }

    public sealed class UnityTransferMaterialBuilder
    {
        public UnityTransferMaterialBuildResult Build(UnityTransferManifestV1 manifest,
            IReadOnlyDictionary<string, DownloadedTransferFile> filesById, string targetDirectory)
        {
            var result = new UnityTransferMaterialBuildResult();
            var materialsDirectory = Path.Combine(targetDirectory, "Materials");
            Directory.CreateDirectory(materialsDirectory);
            var adapter = CreateAdapter(DetectPipeline());

            foreach (var descriptor in manifest.materials ?? new List<UnityTransferMaterial>())
            {
                var unlit = descriptor.shader.IndexOf("unlit", StringComparison.OrdinalIgnoreCase) >= 0;
                var shader = adapter.FindShader(unlit);
                if (shader == null) throw new InvalidOperationException($"Required shader was not found for material {descriptor.name}.");
                var material = new Material(shader) { name = descriptor.name };
                ApplyTextures(material, descriptor, unlit, adapter, filesById, targetDirectory, result);

                var materialPath = Path.Combine(materialsDirectory, UnityTransferManifestValidator.GetStableMaterialFileName(descriptor.name));
                var assetPath = AssetImporter.ToUnityAssetPath(materialPath);
                if (AssetDatabase.LoadMainAssetAtPath(assetPath) != null) AssetDatabase.DeleteAsset(assetPath);
                AssetDatabase.CreateAsset(material, assetPath);
                result.materials.Add(descriptor.name, material);
                result.importedFiles.Add(assetPath);
            }
            AssetDatabase.SaveAssets();
            return result;
        }

        public static string GetPipelineName()
        {
            switch (DetectPipeline())
            {
                case SeeleRenderPipeline.Urp: return "URP";
                case SeeleRenderPipeline.Hdrp: return "HDRP";
                default: return "BUILT_IN";
            }
        }

        private static void ApplyTextures(Material material, UnityTransferMaterial descriptor, bool unlit,
            IUnityMaterialAdapter adapter, IReadOnlyDictionary<string, DownloadedTransferFile> files,
            string targetDirectory, UnityTransferMaterialBuildResult result)
        {
            var textures = descriptor.textures;
            if (textures == null) return;
            if (!string.IsNullOrWhiteSpace(textures.baseColor))
            {
                var texture = ImportTexture(textures.baseColor, files, true, false);
                SetRequiredTexture(material, adapter.BaseMapProperty(unlit), texture, descriptor.name);
                SetOptionalColor(material, "_Color", Color.white);
                SetOptionalColor(material, "_BaseColor", Color.white);
                SetOptionalColor(material, "_UnlitColor", Color.white);
            }
            if (!unlit && !string.IsNullOrWhiteSpace(textures.normal))
            {
                // The real v1 contract does not carry a normal convention. Do not flip channels by guesswork.
                var texture = ImportTexture(textures.normal, files, false, true);
                SetRequiredTexture(material, adapter.NormalMapProperty, texture, descriptor.name);
                adapter.EnableNormal(material);
            }
            if (!unlit && (!string.IsNullOrWhiteSpace(textures.metallic) || !string.IsNullOrWhiteSpace(textures.roughness) ||
                (adapter.IsHdrp && !string.IsNullOrWhiteSpace(textures.occlusion))))
            {
                var packedAssetPath = CreatePackedMap(textures, files, descriptor.name, targetDirectory, adapter.IsHdrp);
                var packed = AssetDatabase.LoadAssetAtPath<Texture2D>(packedAssetPath);
                SetRequiredTexture(material, adapter.PackedMapProperty, packed, descriptor.name);
                adapter.EnablePacked(material);
                result.importedFiles.Add(packedAssetPath);
            }
            if (!unlit && !adapter.IsHdrp && !string.IsNullOrWhiteSpace(textures.occlusion))
            {
                var texture = ImportTexture(textures.occlusion, files, false, false);
                SetRequiredTexture(material, "_OcclusionMap", texture, descriptor.name);
            }
            if (!string.IsNullOrWhiteSpace(textures.emission))
            {
                var texture = ImportTexture(textures.emission, files, true, false);
                SetRequiredTexture(material, adapter.EmissionMapProperty, texture, descriptor.name);
                SetOptionalColor(material, "_EmissionColor", Color.white);
                SetOptionalColor(material, "_EmissiveColor", Color.white);
                adapter.EnableEmission(material);
            }
        }

        private static Texture2D ImportTexture(string fileId, IReadOnlyDictionary<string, DownloadedTransferFile> files, bool srgb, bool normal)
        {
            if (!files.TryGetValue(fileId, out var file)) throw new InvalidOperationException($"Downloaded texture file id was not found: {fileId}.");
            return new AssetImporter().ImportTexture(file.absolutePath, srgb, normal, false);
        }

        private static string CreatePackedMap(UnityTransferMaterialTextures textures,
            IReadOnlyDictionary<string, DownloadedTransferFile> files, string materialName, string targetDirectory, bool hdrp)
        {
            var metallic = LoadOptionalDataTexture(textures.metallic, files);
            var roughness = LoadOptionalDataTexture(textures.roughness, files);
            var occlusion = LoadOptionalDataTexture(textures.occlusion, files);
            var reference = metallic ?? roughness ?? occlusion;
            if (reference == null) throw new InvalidOperationException($"Material {materialName} has no data texture to pack.");
            var width = reference.width;
            var height = reference.height;
            var metallicPixels = metallic == null ? null : ReadPixels(metallic, width, height);
            var roughnessPixels = roughness == null ? null : ReadPixels(roughness, width, height);
            var occlusionPixels = occlusion == null ? null : ReadPixels(occlusion, width, height);
            var outputPixels = new Color[width * height];
            for (var i = 0; i < outputPixels.Length; i++)
                outputPixels[i] = PackMetallicRoughnessPixel(
                    metallicPixels == null ? Color.black : metallicPixels[i],
                    roughnessPixels == null ? Color.black : roughnessPixels[i],
                    occlusionPixels == null ? Color.white : occlusionPixels[i], hdrp,
                    roughnessPixels != null);

            var output = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            output.SetPixels(outputPixels);
            output.Apply();
            var texturesDirectory = Path.Combine(targetDirectory, "Textures");
            Directory.CreateDirectory(texturesDirectory);
            var fileName = Path.GetFileNameWithoutExtension(UnityTransferManifestValidator.GetStableMaterialFileName(materialName));
            var outputPath = Path.Combine(texturesDirectory, fileName + (hdrp ? "_MaskMap.png" : "_MetallicSmoothness.png"));
            File.WriteAllBytes(outputPath, output.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(output);
            var assetPath = AssetImporter.ToUnityAssetPath(outputPath);
            new AssetImporter().ImportTexture(outputPath, false, false, false);
            return assetPath;
        }

        internal static Color PackMetallicRoughnessPixel(Color metallic, Color roughness, Color occlusion,
            bool hdrp, bool hasRoughness)
        {
            var metal = Mathf.Clamp01(metallic.r);
            var smoothness = hasRoughness ? 1f - Mathf.Clamp01(roughness.r) : 1f;
            return hdrp ? new Color(metal, Mathf.Clamp01(occlusion.r), 1f, smoothness) : new Color(metal, 0f, 0f, smoothness);
        }

        private static Texture2D LoadOptionalDataTexture(string path, IReadOnlyDictionary<string, DownloadedTransferFile> files)
        {
            return string.IsNullOrWhiteSpace(path) ? null : ImportTexture(path, files, false, false);
        }

        private static Color[] ReadPixels(Texture texture, int width, int height)
        {
            var temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(texture, temporary);
                RenderTexture.active = temporary;
                var readable = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
                try
                {
                    readable.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                    readable.Apply();
                    return readable.GetPixels();
                }
                finally { UnityEngine.Object.DestroyImmediate(readable); }
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temporary);
            }
        }

        private static void SetRequiredTexture(Material material, string property, Texture texture, string materialName)
        {
            if (!material.HasProperty(property)) throw new InvalidOperationException($"Shader {material.shader.name} is missing required property {property} for material {materialName}.");
            material.SetTexture(property, texture);
        }

        private static void SetOptionalColor(Material material, string property, Color color)
        {
            if (material.HasProperty(property)) material.SetColor(property, color);
        }

        private static SeeleRenderPipeline DetectPipeline()
        {
            var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            if (asset == null) return SeeleRenderPipeline.BuiltIn;
            var name = asset.GetType().FullName ?? asset.GetType().Name;
            if (name.IndexOf("HDRenderPipeline", StringComparison.OrdinalIgnoreCase) >= 0) return SeeleRenderPipeline.Hdrp;
            if (name.IndexOf("UniversalRenderPipeline", StringComparison.OrdinalIgnoreCase) >= 0) return SeeleRenderPipeline.Urp;
            return SeeleRenderPipeline.BuiltIn;
        }

        private static IUnityMaterialAdapter CreateAdapter(SeeleRenderPipeline pipeline)
        {
            if (pipeline == SeeleRenderPipeline.Hdrp) return new HdrpMaterialAdapter();
            if (pipeline == SeeleRenderPipeline.Urp) return new UrpMaterialAdapter();
            return new BuiltInMaterialAdapter();
        }
    }
}
