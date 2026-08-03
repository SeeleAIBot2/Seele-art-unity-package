using System;
using System.IO;
using System.Security.Cryptography;
using NUnit.Framework;
using UnityEngine;

namespace Seele.DccBridge.Editor.Tests
{
    public sealed class UnityTransferContractTests
    {
        [Test]
        public void ManifestV1_WithUnknownOptionalField_IsAccepted()
        {
            var json = ValidManifestJson().Replace("\"transferId\":", "\"futureOptionalField\":true,\"transferId\":");
            Assert.DoesNotThrow(() => UnityTransferManifestValidator.Validate(JsonUtility.FromJson<UnityTransferManifestV1>(json)));
        }

        [Test]
        public void Manifest_WithDifferentVersion_IsRejected()
        {
            var json = ValidManifestJson().Replace("unity-transfer.v1", "unity-transfer.v2");
            Assert.Throws<NotSupportedException>(() => UnityTransferManifestValidator.Validate(JsonUtility.FromJson<UnityTransferManifestV1>(json)));
        }

        [Test]
        public void Manifest_WithUnsupportedCoordinateSystem_IsRejected()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.coordinateSystem = "Y_UP_LEFT_HANDED";
            Assert.Throws<NotSupportedException>(() => UnityTransferManifestValidator.Validate(manifest));
        }

        [Test]
        public void ExpiredManifest_IsRejectedByContractValidator()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.createdAt = "1999-01-01T00:00:00Z";
            manifest.expiresAt = "2000-01-01T00:00:00Z";
            var exception = Assert.Throws<InvalidOperationException>(() =>
                UnityTransferManifestValidator.Validate(manifest));
            StringAssert.Contains("expired", exception.Message.ToLowerInvariant());
        }

        [TestCase(true, false, 0, true)]
        [TestCase(true, true, 0, true)]
        [TestCase(true, true, 1, false)]
        [TestCase(false, false, 0, false)]
        public void EmbeddedTextureExtractionWarning_UsesReturnValueAndFbxReferences(
            bool hadEmbeddedReferences, bool extractionSucceeded, int extractedCount, bool expectedWarning)
        {
            Assert.AreEqual(expectedWarning, AssetImporter.EmbeddedTextureExtractionNeedsWarning(
                hadEmbeddedReferences, extractionSucceeded, extractedCount));
        }

        [Test]
        public void ManifestMaterial_TakesPriorityOverEmbeddedFallback()
        {
            var explicitNames = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal) { "Body" };
            Assert.IsFalse(AssetImporter.ShouldUseEmbeddedMaterialFallback("Body", explicitNames));
            Assert.IsTrue(AssetImporter.ShouldUseEmbeddedMaterialFallback("Wheels", explicitNames));
        }

        [TestCase("../model.fbx")]
        [TestCase("C:\\model.fbx")]
        [TestCase("textures\\base.png")]          // all backslashes are rejected by contract
        [TestCase("textures/CON.png")]
        [TestCase("textures//base.png")]
        // Host-independent rejections: must fail identically on Windows, macOS, and Linux editors.
        [TestCase("C:/model.fbx")]                 // Windows drive-absolute
        [TestCase("c:model.fbx")]                  // Windows drive-relative
        [TestCase("D:\\textures\\base.png")]        // Windows drive-absolute nested
        [TestCase("\\\\server\\share\\model.fbx")]   // UNC share
        [TestCase("//server/share/model.fbx")]     // UNC share, forward slashes
        [TestCase("\\\\?\\C:\\model.fbx")]           // Windows device path (\\?\)
        [TestCase("\\\\.\\PhysicalDrive0\\model.fbx")] // Windows device path (\\.\)
        [TestCase("/model.fbx")]                   // POSIX absolute
        [TestCase("/tmp/model.fbx")]               // POSIX absolute nested
        [TestCase("textures/../model.fbx")]        // traversal mid-path
        [TestCase("..\\model.fbx")]                 // traversal, backslash
        [TestCase("textures/..")]                 // traversal as final segment
        [TestCase("model.fbx:stream")]             // alternate data stream / drive separator
        [TestCase("textures/a:b.png")]             // ':' is forbidden host-independently
        [TestCase("a?b.png")]                      // Windows-forbidden characters
        [TestCase("a*b.png")]
        [TestCase("a<b.png")]
        [TestCase("a>b.png")]
        [TestCase("a|b.png")]
        [TestCase("a\"b.png")]
        [TestCase("textures./base.png")]           // segment ending in '.'
        [TestCase("textures /base.png")]           // segment ending in ' '
        public void UnsafePayloadPath_IsRejected(string path)
        {
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.NormalizeRelativePath(path));
        }

        [Test]
        public void PayloadPath_WithControlCharacter_IsRejected()
        {
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.NormalizeRelativePath("a\tb.png"));
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.NormalizeRelativePath("a\0b.png"));
        }

        [TestCase("model/Crate.fbx", "model/Crate.fbx")]
        [TestCase("a.b/c d.png", "a.b/c d.png")]              // interior dots and spaces are fine
        public void SafePayloadPath_IsAcceptedAndNormalized(string path, string expected)
        {
            Assert.AreEqual(expected, UnityTransferManifestValidator.NormalizeRelativePath(path));
        }

        [Test]
        public void FileVerification_AllowsOptionalSizeOrHash_IncludingNeither()
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "seele");
                string hash;
                using (var stream = File.OpenRead(path))
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
                var size = new FileInfo(path).Length;
                Assert.IsTrue(AssetDownloader.FileMatches(path, size, null));
                Assert.IsTrue(AssetDownloader.FileMatches(path, 0, hash));
                Assert.IsTrue(AssetDownloader.FileMatches(path, size, hash));
                Assert.IsTrue(AssetDownloader.FileMatches(path, 0, null));
                Assert.IsFalse(AssetDownloader.FileMatches(path, size + 1, hash));
            }
            finally { File.Delete(path); }
        }

        [TestCase(0f, 1f)]
        [TestCase(0.5f, 0.5f)]
        [TestCase(1f, 0f)]
        public void Roughness_IsConvertedToSmoothness(float roughness, float expectedSmoothness)
        {
            var packed = UnityTransferMaterialBuilder.PackMetallicRoughnessPixel(
                new Color(0.25f, 0f, 0f), new Color(roughness, 0f, 0f), Color.white, false, true);
            Assert.AreEqual(0.25f, packed.r, 0.001f);
            Assert.AreEqual(expectedSmoothness, packed.a, 0.001f);
        }

        [Test]
        public void SanitizedMaterialNames_StillHaveDistinctStablePaths()
        {
            Assert.AreNotEqual(UnityTransferManifestValidator.GetStableMaterialFileName("A/B"),
                UnityTransferManifestValidator.GetStableMaterialFileName("A\\B"));
        }

        [Test]
        public void SignedUrl_IsSanitizedForLogs()
        {
            Assert.AreEqual("https://cdn.example.com/file.fbx",
                SeeleApiClient.SafeOriginAndPath("https://user:secret@cdn.example.com/file.fbx?signature=secret&expires=1"));
        }

        [Test]
        public void OptionalHashAndSizeMayBeNullOrMissing()
        {
            var json = ValidManifestJson().Replace("\"contentType\":\"application/octet-stream\"",
                "\"contentType\":\"application/octet-stream\",\"sha256\":null,\"sizeBytes\":null");
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(json);
            Assert.AreEqual(0, manifest.files[0].sizeBytes);
            Assert.IsNull(manifest.files[0].sha256);
            Assert.DoesNotThrow(() => UnityTransferManifestValidator.Validate(manifest));
        }

        [Test]
        public void WorkspaceDirectManifest_MayOmitAssetId()
        {
            var json = ValidManifestJson().Replace("\"assetId\":123,", string.Empty);
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(json);
            Assert.AreEqual(0, manifest.assetId);
            Assert.DoesNotThrow(() => UnityTransferManifestValidator.Validate(manifest));
        }

        [Test]
        public void Manifest_WithNegativeAssetId_IsRejected()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.assetId = -1;
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.Validate(manifest));
        }

        [Test]
        public void MaterialTexturesResolveByFileId_NotPayloadPath()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.files.Add(new UnityTransferFile
            {
                id = "texture-0",
                kind = UnityTransferFileKind.Texture,
                path = "textures/base.png",
                downloadUrl = "https://example.com/base.png",
                contentType = "image/png",
            });
            manifest.materials.Add(new UnityTransferMaterial
            {
                name = "Body",
                shader = "PBR",
                textures = new UnityTransferMaterialTextures { baseColor = "texture-0" },
            });
            Assert.DoesNotThrow(() => UnityTransferManifestValidator.Validate(manifest));
            manifest.materials[0].textures.baseColor = "textures/base.png";
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.Validate(manifest));
        }

        [Test]
        public void WebPPolicy_RequiresBackendTranscode()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.files.Add(new UnityTransferFile
            {
                id = "texture-webp",
                kind = UnityTransferFileKind.Texture,
                path = "textures/base.webp",
                downloadUrl = "https://example.com/base.webp",
                contentType = "image/webp",
            });
            var exception = Assert.Throws<NotSupportedException>(() => UnityTransferManifestValidator.Validate(manifest));
            StringAssert.Contains("WEBP_NOT_SUPPORTED", exception.Message);
        }

        [Test]
        public void CreateRequest_AllowsNullCanvasId()
        {
            var json = JsonUtility.ToJson(new UnityTransferCreateRequest { assetId = 12, canvasId = null });
            StringAssert.Contains("\"assetId\":12", json);
            Assert.DoesNotThrow(() => JsonUtility.FromJson<UnityTransferCreateRequest>(json));
        }

        [Test]
        public void CreateRequest_AllowsOpaqueCanvasId()
        {
            var json = JsonUtility.ToJson(new UnityTransferCreateRequest { assetId = 12, canvasId = "uuid-or-opaque-id" });
            StringAssert.Contains("\"canvasId\":\"uuid-or-opaque-id\"", json);
        }

        [Test]
        public void CreateRequestWireJson_OmitsCanvasId_WhenAbsent()
        {
            Assert.AreEqual("{\"assetId\":12}", UnityTransferCreateRequest.SerializeWireJson(12, null));
            Assert.AreEqual("{\"assetId\":12}", UnityTransferCreateRequest.SerializeWireJson(12, ""));
            Assert.AreEqual("{\"assetId\":12}", UnityTransferCreateRequest.SerializeWireJson(12, "   "));
        }

        [Test]
        public void CreateRequestWireJson_IncludesOpaqueCanvasId_WhenPresent()
        {
            Assert.AreEqual("{\"assetId\":12,\"canvasId\":\"uuid-or-opaque-id\"}",
                UnityTransferCreateRequest.SerializeWireJson(12, "uuid-or-opaque-id"));
            // Opaque values are preserved verbatim (':' and '/' are legal in an opaque id).
            Assert.AreEqual("{\"assetId\":7,\"canvasId\":\"cv:123/abc-def\"}",
                UnityTransferCreateRequest.SerializeWireJson(7, "cv:123/abc-def"));
        }

        [Test]
        public void CreateRequestWireJson_EscapesSpecialCharacters()
        {
            Assert.AreEqual("{\"assetId\":12,\"canvasId\":\"a\\\"b\\\\c\"}",
                UnityTransferCreateRequest.SerializeWireJson(12, "a\"b\\c"));
        }

        [Test]
        public void RequestedTransferIdMismatch_IsRejected()
        {
            var task = ValidTask();
            Assert.Throws<InvalidOperationException>(() =>
                SeeleApiClient.ValidateEnvelopeConsistency(task, requestedTransferId: "tr_other"));
        }

        [Test]
        public void TaskAndManifestTransferIdMismatch_IsRejected()
        {
            var task = ValidTask();
            task.manifest.transferId = "tr_other";
            Assert.Throws<InvalidOperationException>(() => SeeleApiClient.ValidateEnvelopeConsistency(task));
        }

        [Test]
        public void TaskAndManifestAssetIdMismatch_IsRejected()
        {
            var task = ValidTask();
            task.manifest.assetId = 999;
            Assert.Throws<InvalidOperationException>(() => SeeleApiClient.ValidateEnvelopeConsistency(task));
        }

        [Test]
        public void MissingManifestAssetId_DoesNotBreakTaskIdentityValidation()
        {
            var task = ValidTask();
            task.manifest.assetId = 0;
            Assert.DoesNotThrow(() => SeeleApiClient.ValidateEnvelopeConsistency(task));
        }

        [Test]
        public void FeatureOrigin_OptionsPreflight_IsAcceptedWithPrivateNetworkCors()
        {
            var request = BridgeRequest("OPTIONS", UnityBridgeServer.FeatureWebOrigin, null);
            var response = UnityBridgeServer.ProcessRequest(request, null);

            Assert.AreEqual(204, response.statusCode);
            Assert.AreEqual(UnityBridgeServer.FeatureWebOrigin, response.headers["Access-Control-Allow-Origin"]);
            Assert.AreEqual("POST, OPTIONS", response.headers["Access-Control-Allow-Methods"]);
            Assert.AreEqual("Content-Type", response.headers["Access-Control-Allow-Headers"]);
            Assert.AreEqual("true", response.headers["Access-Control-Allow-Private-Network"]);
        }

        [Test]
        public void FeatureOrigin_PostTaskBody_IsAcceptedAndForwarded()
        {
            var taskJson = ValidTransferTaskJson(true);
            string acceptedBody = null;
            var response = UnityBridgeServer.ProcessRequest(
                BridgeRequest("POST", UnityBridgeServer.FeatureWebOrigin, taskJson),
                body => acceptedBody = body);

            Assert.AreEqual(202, response.statusCode);
            Assert.AreEqual(taskJson, acceptedBody);
        }

        [Test]
        public void NonAllowlistedOrigin_IsRejected()
        {
            var response = UnityBridgeServer.ProcessRequest(
                BridgeRequest("POST", "https://attacker.example", ValidTransferTaskJson(false)), null);

            Assert.AreEqual(403, response.statusCode);
            Assert.IsFalse(response.headers.ContainsKey("Access-Control-Allow-Origin"));
        }

        [Test]
        public void ImportTransferQueryParameters_AreRejected()
        {
            var request = BridgeRequest("POST", UnityBridgeServer.FeatureWebOrigin, ValidTransferTaskJson(false));
            request.path = "/import-transfer?token=secret";
            var response = UnityBridgeServer.ProcessRequest(request, null);
            Assert.AreEqual(400, response.statusCode);
        }

        [Test]
        public void WorkspaceTaskWithoutAssetId_IsReadyForManifestImport()
        {
            var task = SeeleBridgeWindow.ParseTransferTaskJson(ValidTransferTaskJson(true));
            Assert.AreEqual(0, task.assetId);
            Assert.AreEqual(0, task.manifest.assetId);
            Assert.AreEqual(WorkspaceUnityTransferStatus.Ready, task.status);
        }

        [Test]
        public void Importer_DefensivelyRejectsTaskManifestIdentityMismatch()
        {
            var task = ValidTask();
            task.manifest.transferId = "tr_other";
            Assert.Throws<InvalidOperationException>(() =>
                new UnityTransferImporter().ImportAsync(task, System.Threading.CancellationToken.None));
        }

        private static WorkspaceUnityTransferData ValidTask()
        {
            return new WorkspaceUnityTransferData
            {
                transferId = "tr_1",
                assetId = 123,
                status = WorkspaceUnityTransferStatus.Ready,
                manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson()),
            };
        }

        [Test]
        public void NonModelFbx_IsRejected()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.files.Add(new UnityTransferFile
            {
                id = "extra-fbx",
                kind = UnityTransferFileKind.Metadata,
                path = "extra.fbx",
                downloadUrl = "https://example.com/extra.fbx",
                contentType = "application/octet-stream",
            });
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.Validate(manifest));
        }

        [Test]
        public void Manifest_MustContainExactlyOneFbxKind()
        {
            var manifest = JsonUtility.FromJson<UnityTransferManifestV1>(ValidManifestJson());
            manifest.files.Add(new UnityTransferFile
            {
                id = "model-1",
                kind = UnityTransferFileKind.Fbx,
                path = "second.fbx",
                downloadUrl = "https://example.com/second.fbx",
                contentType = "application/octet-stream",
            });
            Assert.Throws<InvalidOperationException>(() => UnityTransferManifestValidator.Validate(manifest));
        }

        private static string ValidManifestJson()
        {
            return "{\"version\":\"unity-transfer.v1\",\"transferId\":\"tr_1\",\"assetId\":123,\"coordinateSystem\":\"right-handed-y-up\",\"unitScaleMeters\":1.0,\"createdAt\":\"2026-08-02T05:10:00Z\",\"expiresAt\":\"2099-08-02T06:30:00Z\",\"files\":[{\"id\":\"model-0\",\"kind\":\"FBX\",\"path\":\"model/Crate.fbx\",\"downloadUrl\":\"https://example.com/Crate.fbx\",\"contentType\":\"application/octet-stream\"}] ,\"materials\":[]}";
        }

        private static string ValidTransferTaskJson(bool omitAssetId)
        {
            var manifest = omitAssetId
                ? ValidManifestJson().Replace("\"assetId\":123,", string.Empty)
                : ValidManifestJson();
            var taskAsset = omitAssetId ? string.Empty : "\"assetId\":123,";
            return "{\"ok\":true,\"data\":{\"transferId\":\"tr_1\"," + taskAsset +
                "\"canvasId\":\"canvas-1\",\"status\":\"READY\",\"manifest\":" + manifest + "}}";
        }

        private static UnityBridgeHttpRequest BridgeRequest(string method, string origin, string body)
        {
            var request = new UnityBridgeHttpRequest
            {
                method = method,
                path = "/import-transfer",
                body = body,
            };
            request.headers["Origin"] = origin;
            if (body != null) request.headers["Content-Type"] = "application/json";
            return request;
        }
    }
}
