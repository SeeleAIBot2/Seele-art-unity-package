using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Seele.DccBridge.Editor
{
    public sealed class SeeleApiClient
    {
        private const string TransferPath = "/api/v1/app/workspace/unity-transfers";
        private readonly string apiBase;
        private readonly string bearerToken;

        public SeeleApiClient(string apiBase, string bearerToken)
        {
            this.apiBase = ValidateApiBase(apiBase);
            this.bearerToken = bearerToken ?? string.Empty;
        }

        public async Task<WorkspaceUnityTransferData> CreateTransferAsync(long assetId, string canvasId, CancellationToken cancellationToken)
        {
            if (assetId <= 0) throw new ArgumentOutOfRangeException(nameof(assetId));
            var body = UnityTransferCreateRequest.SerializeWireJson(assetId, canvasId);
            using (var request = new UnityWebRequest(apiBase + TransferPath, "POST"))
            {
                request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                ApplyAuthorization(request);
                await SendAsync(request, cancellationToken, "create Unity transfer", 202);
                var data = ParseEnvelope(request.downloadHandler.text, "create Unity transfer");
                ValidateEnvelopeConsistency(data, requestedAssetId: assetId);
                return data;
            }
        }

        public async Task<WorkspaceUnityTransferData> GetUnityTransferAsync(string transferId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(transferId)) throw new ArgumentException("transferId is required.", nameof(transferId));
            var url = apiBase + TransferPath + "/" + UnityWebRequest.EscapeURL(transferId.Trim());
            using (var request = UnityWebRequest.Get(url))
            {
                ApplyAuthorization(request);
                await SendAsync(request, cancellationToken, "query Unity transfer", 200);
                var data = ParseEnvelope(request.downloadHandler.text, "query Unity transfer");
                ValidateEnvelopeConsistency(data, requestedTransferId: transferId.Trim());
                return data;
            }
        }

        public async Task<WorkspaceUnityTransferData> WaitForReadyTransferAsync(string transferId, TimeSpan timeout,
            TimeSpan pollInterval, CancellationToken cancellationToken, Action<WorkspaceUnityTransferData> onProgress = null)
        {
            if (string.IsNullOrWhiteSpace(transferId)) throw new ArgumentException("transferId is required.", nameof(transferId));
            transferId = transferId.Trim();
            if (timeout <= TimeSpan.Zero || pollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var transfer = await GetUnityTransferAsync(transferId, cancellationToken);
                onProgress?.Invoke(transfer);
                switch (transfer.status)
                {
                    case WorkspaceUnityTransferStatus.Ready:
                        if (transfer.manifest == null) throw new InvalidOperationException("READY transfer did not include a manifest.");
                        ValidateEnvelopeConsistency(transfer, requestedTransferId: transferId);
                        UnityTransferManifestValidator.Validate(transfer.manifest);
                        return transfer;
                    case WorkspaceUnityTransferStatus.Pending:
                    case WorkspaceUnityTransferStatus.Preparing:
                        await Task.Delay(pollInterval, cancellationToken);
                        break;
                    case WorkspaceUnityTransferStatus.Failed:
                        throw new InvalidOperationException("Unity transfer failed on the server.");
                    case WorkspaceUnityTransferStatus.Expired:
                        throw new InvalidOperationException("Unity transfer expired before it became ready.");
                    case WorkspaceUnityTransferStatus.Completed:
                        throw new InvalidOperationException("Unity transfer was already completed.");
                    default:
                        throw new InvalidOperationException($"Unsupported Unity transfer status: {transfer.status ?? "<missing>"}.");
                }
            }
            throw new TimeoutException("Timed out waiting for the Unity transfer to become ready.");
        }

        public async Task<UnityTransferManifestV1> WaitForReadyManifestAsync(string transferId, TimeSpan timeout,
            TimeSpan pollInterval, CancellationToken cancellationToken, Action<WorkspaceUnityTransferData> onProgress = null)
        {
            return (await WaitForReadyTransferAsync(transferId, timeout, pollInterval, cancellationToken, onProgress)).manifest;
        }

        // Legacy local-MVP endpoint.
        public async Task<SeeleAssetManifest> GetUnityExportManifestAsync(string assetId)
        {
            if (string.IsNullOrWhiteSpace(assetId)) throw new InvalidOperationException("Asset ID is required.");
            using (var request = UnityWebRequest.Get($"{apiBase}/v1/assets/{UnityWebRequest.EscapeURL(assetId.Trim())}/export?target=unity"))
            {
                ApplyAuthorization(request);
                await SendAsync(request, CancellationToken.None, "request legacy manifest");
                var manifest = JsonUtility.FromJson<SeeleAssetManifest>(request.downloadHandler.text);
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.asset_id))
                    throw new InvalidOperationException("Backend returned an invalid legacy asset manifest.");
                return manifest;
            }
        }

        internal static async Task SendAsync(UnityWebRequest request, CancellationToken cancellationToken, string operationName, long expectedStatusCode = 0)
        {
            request.timeout = 30;
            var operation = request.SendWebRequest();
            while (!operation.isDone)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    request.Abort();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                await Task.Delay(50, cancellationToken);
            }
            if (expectedStatusCode > 0 && request.responseCode != expectedStatusCode)
            {
                var code = TryReadErrorCode(request.downloadHandler?.text);
                throw new InvalidOperationException($"{operationName} failed: {request.method} {SafeOriginAndPath(request.url)} returned HTTP {request.responseCode}{(string.IsNullOrWhiteSpace(code) ? string.Empty : $" ({code})")}.");
            }
            EnsureSuccess(request, operationName);
        }

        internal static Task SendAsync(UnityWebRequest request)
        {
            return SendAsync(request, CancellationToken.None, "request");
        }

        internal static void EnsureSuccess(UnityWebRequest request, string operationName)
        {
#if UNITY_2020_2_OR_NEWER
            var failed = request.result != UnityWebRequest.Result.Success;
#else
            var failed = request.isNetworkError || request.isHttpError;
#endif
            if (failed)
                throw new InvalidOperationException($"{operationName} failed: {request.method} {SafeOriginAndPath(request.url)} returned HTTP {request.responseCode}.");
        }

        private void ApplyAuthorization(UnityWebRequest request)
        {
            if (!string.IsNullOrWhiteSpace(bearerToken)) request.SetRequestHeader("Authorization", "Bearer " + bearerToken);
        }

        private static WorkspaceUnityTransferData ParseEnvelope(string json, string operationName)
        {
            var envelope = JsonUtility.FromJson<WorkspaceUnityTransferEnvelope>(json);
            if (envelope == null || !envelope.ok || envelope.data == null)
            {
                var code = envelope?.error?.code;
                throw new InvalidOperationException($"{operationName} returned an API error{(string.IsNullOrWhiteSpace(code) ? string.Empty : $" ({code})")}.");
            }
            if (string.IsNullOrWhiteSpace(envelope.data.transferId))
                throw new InvalidOperationException($"{operationName} returned an invalid response.");
            return envelope.data;
        }

        internal static void ValidateEnvelopeConsistency(WorkspaceUnityTransferData data,
            string requestedTransferId = null, long? requestedAssetId = null)
        {
            if (data == null) throw new InvalidOperationException("Transfer response data is missing.");
            if (!string.IsNullOrEmpty(requestedTransferId) &&
                !string.Equals(requestedTransferId, data.transferId, StringComparison.Ordinal))
                throw new InvalidOperationException("Transfer response ID does not match the requested transfer.");
            if (requestedAssetId.HasValue && data.assetId > 0 && data.assetId != requestedAssetId.Value)
                throw new InvalidOperationException("Transfer response asset ID does not match the requested asset.");
            if (data.manifest == null) return;
            if (!string.Equals(data.transferId, data.manifest.transferId, StringComparison.Ordinal))
                throw new InvalidOperationException("Transfer task and manifest IDs do not match.");
            if (data.assetId > 0 && data.manifest.assetId > 0 && data.assetId != data.manifest.assetId)
                throw new InvalidOperationException("Transfer task and manifest asset IDs do not match.");
        }

        private static string TryReadErrorCode(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonUtility.FromJson<WorkspaceUnityTransferEnvelope>(json)?.error?.code; }
            catch { return null; }
        }

        private static string ValidateApiBase(string value)
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? UnityTransferContract.DefaultApiBase : value.Trim().TrimEnd('/');
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
                (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                throw new InvalidOperationException("API base must be HTTPS, or loopback HTTP for local development.");
            return normalized;
        }

        internal static string SafeOriginAndPath(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "<redacted-url>";
            return uri.Scheme + "://" + uri.Authority + uri.AbsolutePath;
        }
    }
}
