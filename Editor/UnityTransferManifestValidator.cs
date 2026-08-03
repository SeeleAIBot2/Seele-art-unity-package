using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Seele.DccBridge.Editor
{
    public static class UnityTransferManifestValidator
    {
        private static readonly Regex Sha256Pattern = new Regex("^[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> TextureExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".tga", ".exr", ".hdr"
        };

        public static void Validate(UnityTransferManifestV1 manifest)
        {
            if (manifest == null) throw new InvalidOperationException("Manifest response was empty.");
            if (!string.Equals(manifest.version, UnityTransferContract.Version, StringComparison.Ordinal))
                throw new NotSupportedException($"Unsupported Unity transfer version: {manifest.version ?? "<missing>"}.");
            Require(manifest.transferId, "transferId");
            // Workspace direct transfers may omit assetId. JsonUtility represents an omitted
            // integer as zero, so zero is the wire-compatible "not supplied" value.
            if (manifest.assetId < 0) throw new InvalidOperationException("assetId cannot be negative.");
            Require(manifest.coordinateSystem, "coordinateSystem");
            if (!string.Equals(manifest.coordinateSystem, UnityTransferContract.CoordinateSystem, StringComparison.Ordinal))
                throw new NotSupportedException($"Unsupported coordinateSystem: {manifest.coordinateSystem}.");
            if (!IsFinite(manifest.unitScaleMeters) || manifest.unitScaleMeters <= 0f)
                throw new InvalidOperationException("unitScaleMeters must be finite and greater than zero.");
            ValidateTimes(manifest.createdAt, manifest.expiresAt);

            if (manifest.files == null || manifest.files.Count == 0)
                throw new InvalidOperationException("Manifest must contain files.");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filesById = new Dictionary<string, UnityTransferFile>(StringComparer.Ordinal);
            var fbxCount = 0;
            var modelCount = 0;
            foreach (var file in manifest.files)
            {
                ValidateFile(file);
                var normalizedPath = NormalizeRelativePath(file.path);
                if (filesById.ContainsKey(file.id)) throw new InvalidOperationException($"Duplicate payload id: {file.id}.");
                filesById.Add(file.id, file);
                if (!paths.Add(normalizedPath)) throw new InvalidOperationException($"Duplicate payload path: {normalizedPath}.");
                var isFbx = string.Equals(Path.GetExtension(normalizedPath), ".fbx", StringComparison.OrdinalIgnoreCase);
                if (isFbx) fbxCount++;
                if (IsFbxKind(file.kind))
                {
                    modelCount++;
                    if (!isFbx) throw new InvalidOperationException("The FBX payload must use the .fbx extension.");
                }
                else if (isFbx)
                {
                    throw new InvalidOperationException("Only the primary FBX payload may use the .fbx extension.");
                }
            }

            if (modelCount != 1 || fbxCount != 1)
                throw new InvalidOperationException("Manifest must contain exactly one primary FBX payload.");

            ValidateMaterials(manifest.materials, filesById);
        }

        private static void ValidateFile(UnityTransferFile file)
        {
            if (file == null) throw new InvalidOperationException("Manifest contains a null file entry.");
            Require(file.id, "files[].id");
            if (!IsOneOf(file.kind, UnityTransferFileKind.Fbx, UnityTransferFileKind.Texture, UnityTransferFileKind.Metadata, UnityTransferFileKind.Thumbnail))
                throw new InvalidOperationException($"Unsupported file kind: {file.kind}.");
            Require(file.path, "files[].path");
            Require(file.downloadUrl, $"files[{file.path}].downloadUrl");
            Require(file.contentType, $"files[{file.path}].contentType");
            NormalizeRelativePath(file.path);
            if (file.sizeBytes < 0) throw new InvalidOperationException($"sizeBytes cannot be negative for {file.path}.");
            if (!string.IsNullOrWhiteSpace(file.sha256) && !Sha256Pattern.IsMatch(file.sha256))
                throw new InvalidOperationException($"Invalid SHA-256 for {file.path}.");
            if (!Uri.TryCreate(file.downloadUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new InvalidOperationException($"Invalid downloadUrl for {file.path}.");
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
                throw new InvalidOperationException($"Insecure non-local downloadUrl for {file.path}.");

            var extension = Path.GetExtension(file.path);
            if (string.Equals(file.kind, UnityTransferFileKind.Texture, StringComparison.Ordinal) &&
                string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("WEBP_NOT_SUPPORTED: Workspace must transcode WebP textures to PNG, JPG, TGA, EXR, or HDR before creating a Unity transfer.");
            if (IsFbxKind(file.kind) &&
                !string.Equals(file.contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.contentType, "model/fbx", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.contentType, "application/vnd.autodesk.fbx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"FBX payload has an unsupported contentType: {file.contentType}.");
            if (string.Equals(file.kind, UnityTransferFileKind.Texture, StringComparison.Ordinal) && !TextureExtensions.Contains(extension))
                throw new InvalidOperationException($"Unsupported texture extension: {file.path}.");
            if (string.Equals(file.kind, UnityTransferFileKind.Texture, StringComparison.Ordinal) &&
                !file.contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"TEXTURE payload must use an image contentType: {file.path}.");
        }

        private static void ValidateMaterials(List<UnityTransferMaterial> materials, IReadOnlyDictionary<string, UnityTransferFile> filesById)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var outputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var profilesByTexture = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var material in materials ?? new List<UnityTransferMaterial>())
            {
                if (material == null) throw new InvalidOperationException("Manifest contains a null material.");
                Require(material.name, "materials[].name");
                Require(material.shader, $"materials[{material.name}].shader");
                if (!names.Add(material.name)) throw new InvalidOperationException($"Duplicate material name: {material.name}.");
                var outputName = GetStableMaterialFileName(material.name);
                if (!outputNames.Add(outputName)) throw new InvalidOperationException($"Material output path collision: {outputName}.");
                if (material.textures == null) continue;
                ValidateTextureSemantic(material.textures.baseColor, "SRGB", "baseColor", filesById, profilesByTexture);
                ValidateTextureSemantic(material.textures.emission, "SRGB", "emission", filesById, profilesByTexture);
                ValidateTextureSemantic(material.textures.normal, "NORMAL", "normal", filesById, profilesByTexture);
                ValidateTextureSemantic(material.textures.metallic, "LINEAR", "metallic", filesById, profilesByTexture);
                ValidateTextureSemantic(material.textures.roughness, "LINEAR", "roughness", filesById, profilesByTexture);
                ValidateTextureSemantic(material.textures.occlusion, "LINEAR", "occlusion", filesById, profilesByTexture);
            }
        }

        private static void ValidateTextureSemantic(string path, string profile, string semantic,
            IReadOnlyDictionary<string, UnityTransferFile> filesById, IDictionary<string, string> profilesByTexture)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!filesById.TryGetValue(path, out var file) || !string.Equals(file.kind, UnityTransferFileKind.Texture, StringComparison.Ordinal))
                throw new InvalidOperationException($"Material {semantic} references a missing TEXTURE file id: {path}.");
            if (profilesByTexture.TryGetValue(path, out var existing) && !string.Equals(existing, profile, StringComparison.Ordinal))
                throw new InvalidOperationException($"Texture file id {path} is reused with incompatible importer profiles: {existing} and {profile}.");
            profilesByTexture[path] = profile;
        }

        // Host-independent forbidden characters in a single path segment. Superset of the
        // Windows-invalid set so validation behaves identically on every editor host.
        private static readonly char[] ForbiddenSegmentChars = { '<', '>', ':', '"', '|', '?', '*' };
        private static readonly Regex DrivePrefixPattern = new Regex("^[A-Za-z]:", RegexOptions.CultureInvariant);

        public static string NormalizeRelativePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || ContainsControlCharacter(value))
                throw new InvalidOperationException($"Unsafe payload path: {value}.");
            // The contract uses forward-slash relative paths. Reject backslashes instead of
            // normalizing them so they cannot be used for platform-dependent traversal tricks.
            if (value.IndexOf('\\') >= 0)
                throw new InvalidOperationException($"Unsafe payload path: {value}.");
            // Path.IsPathRooted only knows the current host and throws on some payloads,
            // so explicit host-independent checks run first and it is only a backstop.
            if (Path.IsPathRooted(value) ||
                value.StartsWith("/", StringComparison.Ordinal) || value.StartsWith("\\", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unsafe payload path: {value}.");
            // Windows drive paths ("C:", "c:/") and UNC / device paths ("\\server\\share",
            // "\\?\...", "\\.\..."). The leading-separator check above already covers raw UNC
            // and device prefixes; this catches drive-relative and drive-absolute forms and
            // any ':' segment separator tricks.
            if (DrivePrefixPattern.IsMatch(value))
                throw new InvalidOperationException($"Unsafe payload path: {value}.");
            var parts = value.Split('/');
            if (parts.Length == 0) throw new InvalidOperationException($"Unsafe payload path: {value}.");
            foreach (var part in parts)
            {
                if (string.IsNullOrWhiteSpace(part) || part == "." || part == ".." ||
                    part.IndexOfAny(ForbiddenSegmentChars) >= 0 || ContainsControlCharacter(part) ||
                    part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Unsafe payload path: {value}.");
                ValidateReservedName(part);
            }
            return string.Join("/", parts);
        }

        private static bool ContainsControlCharacter(string value)
        {
            foreach (var character in value)
                if (char.IsControl(character)) return true;
            return false;
        }

        public static string GetStableMaterialFileName(string materialName)
        {
            var safe = materialName.Trim();
            foreach (var invalid in ForbiddenSegmentChars) safe = safe.Replace(invalid, '_');
            safe = safe.Replace('/', '_').Replace('\\', '_');
            var hash = StableHash(materialName);
            return $"{safe}_{hash}.mat";
        }

        private static string StableHash(string value)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (var character in value) { hash ^= character; hash *= 16777619; }
                return hash.ToString("x8");
            }
        }

        private static void ValidateReservedName(string fileName)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName).ToUpperInvariant();
            var reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            if (reserved.Contains(stem)) throw new InvalidOperationException($"Reserved payload path segment: {fileName}.");
        }

        private static void ValidateTimes(string createdAt, string expiresAt)
        {
            if (string.IsNullOrWhiteSpace(createdAt) && string.IsNullOrWhiteSpace(expiresAt)) return;
            if (!DateTimeOffset.TryParse(createdAt, out var created)) throw new InvalidOperationException("createdAt must be an RFC3339 timestamp.");
            if (!DateTimeOffset.TryParse(expiresAt, out var expires)) throw new InvalidOperationException("expiresAt must be an RFC3339 timestamp.");
            if (created > expires) throw new InvalidOperationException("createdAt cannot be later than expiresAt.");
            if (expires <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Manifest has expired; create a new transfer to obtain fresh download URLs.");
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        internal static bool IsFbxKind(string value) => string.Equals(value, UnityTransferFileKind.Fbx, StringComparison.Ordinal);
        private static bool IsOneOf(string value, params string[] allowed) => allowed.Any(item => string.Equals(value, item, StringComparison.Ordinal));
        private static void Require(string value, string field)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Manifest is missing {field}.");
        }
    }
}
