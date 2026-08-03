using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Seele.DccBridge.Editor
{
    internal sealed class UnityBridgeHttpRequest
    {
        public string method;
        public string path;
        public Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string body;
    }

    internal sealed class UnityBridgeHttpResponse
    {
        public int statusCode;
        public string body;
        public readonly Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class UnityBridgeHttpException : Exception
    {
        public readonly int statusCode;
        public readonly string errorCode;

        public UnityBridgeHttpException(int statusCode, string errorCode) : base(errorCode)
        {
            this.statusCode = statusCode;
            this.errorCode = errorCode;
        }
    }

    [InitializeOnLoad]
    internal static class UnityBridgeServer
    {
        internal const int BridgePort = 9877;
        private const int MaxHeaderBytes = 32 * 1024;
        internal const int MaxRequestBodyBytes = 4 * 1024 * 1024;
        internal const string FeatureWebOrigin = "https://code4agent-feature-web-asset-generate-tab.seele.chat";

        private static readonly ConcurrentQueue<Action> MainThreadActions = new ConcurrentQueue<Action>();
        private static TcpListener listener;
        private static Thread serverThread;
        private static volatile bool running;
        internal static bool IsRunning => running;

        static UnityBridgeServer()
        {
            EditorApplication.update += DrainMainThreadActions;
            Start();
        }

        private static void Start()
        {
            if (running) return;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, BridgePort);
                listener.Start();
                running = true;
                serverThread = new Thread(ServerLoop)
                {
                    IsBackground = true,
                    Name = "Seele Unity Bridge Server",
                };
                serverThread.Start();
                Debug.Log($"[Seele Art Unity] Unity bridge server listening at http://127.0.0.1:{BridgePort}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Seele Art Unity] Could not start Unity bridge server on port {BridgePort}: {ex.Message}");
            }
        }

        private static void ServerLoop()
        {
            while (running)
            {
                try
                {
                    var client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
                }
                catch (SocketException)
                {
                    if (running)
                        MainThreadActions.Enqueue(() => Debug.LogWarning("[Seele Art Unity] Unity bridge socket error."));
                }
                catch (Exception ex)
                {
                    var errorType = ex.GetType().Name;
                    MainThreadActions.Enqueue(() => Debug.LogWarning($"[Seele Art Unity] Local bridge request failed ({errorType})."));
                }
            }
        }

        private static void HandleClient(TcpClient client)
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            using (client)
            using (var stream = client.GetStream())
            {
                UnityBridgeHttpResponse response;
                try
                {
                    var request = ReadRequest(stream);
                    response = ProcessRequest(request, taskJson =>
                        MainThreadActions.Enqueue(() => SeeleBridgeWindow.ImportTransferTaskJson(taskJson)));
                }
                catch (UnityBridgeHttpException exception)
                {
                    response = ErrorResponse(exception.statusCode, exception.errorCode);
                }
                catch
                {
                    response = ErrorResponse(400, "invalid_request");
                }
                WriteResponse(stream, response);
            }
        }

        internal static UnityBridgeHttpResponse ProcessRequest(UnityBridgeHttpRequest request, Action<string> acceptTaskJson)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.method) || string.IsNullOrWhiteSpace(request.path))
                return ErrorResponse(400, "invalid_request");

            var path = request.path.Split('?')[0];
            if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
                return string.Equals(request.method, "GET", StringComparison.Ordinal)
                    ? JsonResponse(200, "{\"ok\":true}")
                    : ErrorResponse(405, "method_not_allowed");

            if (!string.Equals(path, "/import-transfer", StringComparison.Ordinal))
                return ErrorResponse(404, "not_found");
            if (request.path.IndexOf('?') >= 0)
                return ErrorResponse(400, "query_not_allowed");

            request.headers.TryGetValue("Origin", out var origin);
            if (!IsAllowedOrigin(origin)) return ErrorResponse(403, "origin_not_allowed");

            if (string.Equals(request.method, "OPTIONS", StringComparison.Ordinal))
                return AddCorsHeaders(new UnityBridgeHttpResponse { statusCode = 204, body = string.Empty }, origin);

            if (!string.Equals(request.method, "POST", StringComparison.Ordinal))
                return AddCorsHeaders(ErrorResponse(405, "method_not_allowed"), origin);

            request.headers.TryGetValue("Content-Type", out var contentType);
            if (string.IsNullOrWhiteSpace(contentType) ||
                !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                return AddCorsHeaders(ErrorResponse(415, "content_type_must_be_json"), origin);

            if (string.IsNullOrWhiteSpace(request.body))
                return AddCorsHeaders(ErrorResponse(400, "empty_body"), origin);
            if (Encoding.UTF8.GetByteCount(request.body) > MaxRequestBodyBytes)
                return AddCorsHeaders(ErrorResponse(413, "request_body_too_large"), origin);

            try
            {
                SeeleBridgeWindow.ParseTransferTaskJson(request.body);
            }
            catch
            {
                return AddCorsHeaders(ErrorResponse(400, "invalid_transfer_task"), origin);
            }

            acceptTaskJson?.Invoke(request.body);
            return AddCorsHeaders(JsonResponse(202, "{\"accepted\":true}"), origin);
        }

        internal static bool IsAllowedOrigin(string origin)
        {
            if (string.Equals(origin, FeatureWebOrigin, StringComparison.Ordinal)) return true;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/") return false;
            return uri.IsLoopback;
        }

        private static UnityBridgeHttpRequest ReadRequest(Stream stream)
        {
            var headerBytes = ReadHeaderBytes(stream);
            var headerText = Encoding.ASCII.GetString(headerBytes);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var requestParts = lines[0].Split(' ');
            if (requestParts.Length != 3 || !requestParts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                throw new UnityBridgeHttpException(400, "invalid_request_line");

            var request = new UnityBridgeHttpRequest { method = requestParts[0], path = requestParts[1] };
            for (var index = 1; index < lines.Length; index++)
            {
                if (string.IsNullOrEmpty(lines[index])) continue;
                var colon = lines[index].IndexOf(':');
                if (colon <= 0) throw new UnityBridgeHttpException(400, "invalid_header");
                var name = lines[index].Substring(0, colon).Trim();
                var value = lines[index].Substring(colon + 1).Trim();
                if (request.headers.ContainsKey(name)) throw new UnityBridgeHttpException(400, "duplicate_header");
                request.headers.Add(name, value);
            }

            var contentLength = 0;
            if (request.headers.TryGetValue("Content-Length", out var rawContentLength) &&
                (!int.TryParse(rawContentLength, out contentLength) || contentLength < 0))
                throw new UnityBridgeHttpException(400, "invalid_content_length");
            if (contentLength > MaxRequestBodyBytes)
                throw new UnityBridgeHttpException(413, "request_body_too_large");
            if (string.Equals(request.method, "POST", StringComparison.Ordinal) &&
                !request.headers.ContainsKey("Content-Length"))
                throw new UnityBridgeHttpException(411, "content_length_required");

            var bodyBytes = new byte[contentLength];
            ReadExactly(stream, bodyBytes, contentLength);
            request.body = new UTF8Encoding(false, true).GetString(bodyBytes);
            return request;
        }

        private static byte[] ReadHeaderBytes(Stream stream)
        {
            using (var buffer = new MemoryStream())
            {
                var matched = 0;
                var terminator = new byte[] { 13, 10, 13, 10 };
                while (buffer.Length < MaxHeaderBytes)
                {
                    var value = stream.ReadByte();
                    if (value < 0) throw new UnityBridgeHttpException(400, "incomplete_headers");
                    buffer.WriteByte((byte)value);
                    matched = value == terminator[matched] ? matched + 1 : value == terminator[0] ? 1 : 0;
                    if (matched == terminator.Length)
                    {
                        var bytes = buffer.ToArray();
                        Array.Resize(ref bytes, bytes.Length - terminator.Length);
                        return bytes;
                    }
                }
            }
            throw new UnityBridgeHttpException(431, "headers_too_large");
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) throw new UnityBridgeHttpException(400, "incomplete_body");
                offset += read;
            }
        }

        private static UnityBridgeHttpResponse AddCorsHeaders(UnityBridgeHttpResponse response, string origin)
        {
            response.headers["Access-Control-Allow-Origin"] = origin;
            response.headers["Access-Control-Allow-Methods"] = "POST, OPTIONS";
            response.headers["Access-Control-Allow-Headers"] = "Content-Type";
            response.headers["Access-Control-Allow-Private-Network"] = "true";
            response.headers["Vary"] = "Origin";
            return response;
        }

        private static UnityBridgeHttpResponse JsonResponse(int statusCode, string body)
        {
            return new UnityBridgeHttpResponse { statusCode = statusCode, body = body ?? string.Empty };
        }

        private static UnityBridgeHttpResponse ErrorResponse(int statusCode, string code)
        {
            return JsonResponse(statusCode, $"{{\"error\":\"{code}\"}}");
        }

        private static void DrainMainThreadActions()
        {
            while (MainThreadActions.TryDequeue(out var action)) action.Invoke();
        }

        private static void WriteResponse(Stream stream, UnityBridgeHttpResponse response)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(response.body ?? string.Empty);
            var builder = new StringBuilder();
            builder.Append("HTTP/1.1 ").Append(response.statusCode).Append(' ').Append(StatusText(response.statusCode)).Append("\r\n");
            builder.Append("Content-Type: application/json; charset=utf-8\r\n");
            foreach (var header in response.headers)
                builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            builder.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\nConnection: close\r\n\r\n");
            var headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (bodyBytes.Length > 0) stream.Write(bodyBytes, 0, bodyBytes.Length);
        }

        private static string StatusText(int statusCode)
        {
            switch (statusCode)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 411: return "Length Required";
                case 413: return "Payload Too Large";
                case 415: return "Unsupported Media Type";
                case 431: return "Request Header Fields Too Large";
                default: return "Error";
            }
        }
    }
}
