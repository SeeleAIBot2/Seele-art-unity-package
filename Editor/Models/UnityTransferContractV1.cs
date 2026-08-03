using System;
using System.Collections.Generic;

namespace Seele.DccBridge.Editor
{
    public static class UnityTransferContract
    {
        public const string Version = "unity-transfer.v1";
        public const string CoordinateSystem = "right-handed-y-up";
        public const string DefaultApiBase = "https://admin.seeles.ai";
    }

    public static class WorkspaceUnityTransferStatus
    {
        public const string Pending = "PENDING";
        public const string Preparing = "PREPARING";
        public const string Ready = "READY";
        public const string Completed = "COMPLETED";
        public const string Failed = "FAILED";
        public const string Expired = "EXPIRED";
    }

    public static class UnityTransferFileKind
    {
        public const string Fbx = "FBX";
        public const string Texture = "TEXTURE";
        public const string Metadata = "METADATA";
        public const string Thumbnail = "THUMBNAIL";
    }

    [Serializable]
    public sealed class UnityTransferCreateRequest
    {
        public long assetId;
        public string canvasId;

        // Contract: canvasId is optional and must be omitted from the wire payload when absent.
        // JsonUtility cannot omit fields and serializes null strings as "", so the request body
        // is built explicitly. A present canvasId is an opaque string and is preserved verbatim
        // (leading/trailing whitespace trimmed, consistent with previous behavior).
        public static string SerializeWireJson(long assetId, string canvasId)
        {
            var body = "{\"assetId\":" + assetId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(canvasId))
                body += ",\"canvasId\":\"" + EscapeJsonString(canvasId.Trim()) + "\"";
            return body + "}";
        }

        private static string EscapeJsonString(string value)
        {
            var builder = new System.Text.StringBuilder(value.Length);
            foreach (var character in value)
            {
                switch (character)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (character < 0x20) builder.Append("\\u").Append(((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                        else builder.Append(character);
                        break;
                }
            }
            return builder.ToString();
        }
    }

    [Serializable]
    public sealed class WorkspaceUnityTransferEnvelope
    {
        public bool ok;
        public WorkspaceUnityTransferData data;
        public WorkspaceApiError error;
    }

    [Serializable]
    public sealed class WorkspaceUnityTransferData
    {
        public string transferId;
        public long assetId;
        public string canvasId;
        public string status;
        public int progress;
        public string createdAt;
        public string expiresAt;
        public UnityTransferManifestV1 manifest;
    }

    [Serializable]
    public sealed class WorkspaceApiError
    {
        public string code;
        public string message;
    }

    [Serializable]
    public sealed class UnityTransferManifestV1
    {
        public string version;
        public string transferId;
        public long assetId;
        public string coordinateSystem;
        public float unitScaleMeters;
        public string createdAt;
        public string expiresAt;
        public List<UnityTransferFile> files = new List<UnityTransferFile>();
        public List<UnityTransferMaterial> materials = new List<UnityTransferMaterial>();
    }

    [Serializable]
    public sealed class UnityTransferFile
    {
        public string id;
        public string kind;
        public string path;
        public string downloadUrl;
        public string contentType;

        // JsonUtility maps missing/null numeric values to zero. In v1, <= 0 means unspecified.
        public long sizeBytes;
        public string sha256;
    }

    [Serializable]
    public sealed class UnityTransferMaterial
    {
        public string name;
        public string shader;
        public UnityTransferMaterialTextures textures;
    }

    [Serializable]
    public sealed class UnityTransferMaterialTextures
    {
        public string baseColor;
        public string normal;
        public string metallic;
        public string roughness;
        public string emission;
        public string occlusion;
    }

    public sealed class DownloadedTransferFile
    {
        public UnityTransferFile descriptor;
        public string absolutePath;
        public string assetPath;
    }

    public sealed class UnityTransferIssue
    {
        public string code;
        public string message;
        public string context;

        public static UnityTransferIssue Create(string code, string message, string context = null)
        {
            return new UnityTransferIssue { code = code, message = message, context = context };
        }
    }
}
