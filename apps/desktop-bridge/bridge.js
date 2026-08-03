const http = require("http");
const { URL } = require("url");

const bridgePort = Number(process.env.SEELE_DESKTOP_BRIDGE_PORT || 8765);
const unityPort = Number(process.env.SEELE_UNITY_BRIDGE_PORT || 9877);
const defaultBackendUrl = process.env.SEELE_BACKEND_URL || "http://127.0.0.1:8787";
const legacyRoutesEnabled = process.env.SEELE_ENABLE_LEGACY_ROUTES === "1";
const allowedOrigins = new Set([
  "http://127.0.0.1:8088",
  "http://localhost:8088",
  "http://127.0.0.1:8703",
  "http://localhost:8703",
  "http://127.0.0.1:5173",
  "http://localhost:5173",
]);

function corsHeaders(req) {
  const origin = req.headers.origin;
  if (!origin || !allowedOrigins.has(origin)) {
    return {};
  }

  return {
    "access-control-allow-origin": origin,
    "access-control-allow-methods": "GET, OPTIONS",
    "access-control-allow-headers": "content-type",
    vary: "Origin",
  };
}

function sendJson(req, res, statusCode, payload) {
  const body = JSON.stringify(payload, null, 2);
  res.writeHead(statusCode, {
    ...corsHeaders(req),
    "content-type": "application/json; charset=utf-8",
    "content-length": Buffer.byteLength(body),
  });
  res.end(body);
}

function parseTransferUrl(raw) {
  const isWorkspaceTransfer = raw.startsWith("seele-art-unity://import");
  const url = isWorkspaceTransfer
    ? new URL(raw.replace("seele-art-unity://import", "http://127.0.0.1/import-transfer"))
    : raw.startsWith("dccbridge://transfer-direct")
    ? new URL(raw.replace("dccbridge://transfer-direct", "http://127.0.0.1/transfer-direct"))
    : raw.startsWith("dccbridge://")
      ? new URL(raw.replace("dccbridge://transfer", "http://127.0.0.1/transfer"))
      : new URL(raw, `http://127.0.0.1:${bridgePort}`);

  return {
    assetId: url.searchParams.get("assetId") || "test-model",
    backendUrl: url.searchParams.get("backendUrl") || defaultBackendUrl,
    token: url.searchParams.get("token") || "",
    jobId: url.searchParams.get("jobId") || "",
    code: url.searchParams.get("code") || "",
    transferId: url.searchParams.get("transferId") || url.searchParams.get("transfer_id") || "",
    isWorkspaceTransfer,
  };
}

function parseDirectTransferUrl(raw) {
  const url = raw.startsWith("dccbridge://transfer-direct")
    ? new URL(raw.replace("dccbridge://transfer-direct", "http://127.0.0.1/transfer-direct"))
    : new URL(raw, `http://127.0.0.1:${bridgePort}`);

  return {
    assetId: url.searchParams.get("assetId") || "direct-asset",
    fileUrl: url.searchParams.get("fileUrl") || "",
    fileName: url.searchParams.get("fileName") || "",
    token: url.searchParams.get("token") || "",
  };
}

function forwardToUnity(transfer) {
  return new Promise((resolve, reject) => {
    if (transfer.isWorkspaceTransfer) {
      if (!transfer.transferId) {
        reject(new Error("transferId is required."));
        return;
      }
      const workspaceParams = new URLSearchParams({ transferId: transfer.transferId });
      forwardUnityPath(`/import-transfer?${workspaceParams.toString()}`).then(resolve, reject);
      return;
    }
    const params = new URLSearchParams({
      assetId: transfer.assetId,
      backendUrl: transfer.backendUrl,
    });

    if (transfer.token) params.set("token", transfer.token);
    if (transfer.jobId) params.set("jobId", transfer.jobId);
    if (transfer.code) params.set("code", transfer.code);

    const req = http.request(
      {
        hostname: "127.0.0.1",
        port: unityPort,
        path: `/import?${params.toString()}`,
        method: "GET",
        timeout: 5000,
      },
      (res) => {
        const chunks = [];
        res.on("data", (chunk) => chunks.push(chunk));
        res.on("end", () => {
          const body = Buffer.concat(chunks).toString("utf8");
          if (res.statusCode >= 200 && res.statusCode < 300) {
            resolve({ statusCode: res.statusCode, body });
          } else {
            reject(new Error(`Unity returned ${res.statusCode}: ${body}`));
          }
        });
      }
    );

    req.on("error", reject);
    req.on("timeout", () => {
      req.destroy(new Error("Timed out connecting to Unity bridge server."));
    });
    req.end();
  });
}

function forwardUnityPath(path) {
  return new Promise((resolve, reject) => {
    const req = http.request(
      { hostname: "127.0.0.1", port: unityPort, path, method: "GET", timeout: 5000 },
      (res) => {
        const chunks = [];
        res.on("data", (chunk) => chunks.push(chunk));
        res.on("end", () => {
          const body = Buffer.concat(chunks).toString("utf8");
          if (res.statusCode >= 200 && res.statusCode < 300) resolve({ statusCode: res.statusCode, body });
          else reject(new Error(`Unity returned ${res.statusCode}.`));
        });
      }
    );
    req.on("error", reject);
    req.on("timeout", () => req.destroy(new Error("Timed out connecting to Unity bridge server.")));
    req.end();
  });
}

function forwardDirectToUnity(transfer) {
  return new Promise((resolve, reject) => {
    if (!transfer.fileUrl) {
      reject(new Error("fileUrl is required for direct transfer."));
      return;
    }

    const params = new URLSearchParams({
      assetId: transfer.assetId,
      fileUrl: transfer.fileUrl,
    });

    if (transfer.fileName) params.set("fileName", transfer.fileName);
    if (transfer.token) params.set("token", transfer.token);

    const req = http.request(
      {
        hostname: "127.0.0.1",
        port: unityPort,
        path: `/import-direct?${params.toString()}`,
        method: "GET",
        timeout: 5000,
      },
      (res) => {
        const chunks = [];
        res.on("data", (chunk) => chunks.push(chunk));
        res.on("end", () => {
          const body = Buffer.concat(chunks).toString("utf8");
          if (res.statusCode >= 200 && res.statusCode < 300) {
            resolve({ statusCode: res.statusCode, body });
          } else {
            reject(new Error(`Unity returned ${res.statusCode}: ${body}`));
          }
        });
      }
    );

    req.on("error", reject);
    req.on("timeout", () => {
      req.destroy(new Error("Timed out connecting to Unity bridge server."));
    });
    req.end();
  });
}

async function handleTransfer(req, res) {
  try {
    const transfer = parseTransferUrl(req.url);
    const unityResponse = await forwardToUnity(transfer);
    sendJson(req, res, 202, {
      accepted: true,
      unity: unityResponse,
    });
  } catch (error) {
    sendJson(req, res, 502, {
      accepted: false,
      error: error.message,
    });
  }
}

async function handleDirectTransfer(req, res) {
  try {
    const transfer = parseDirectTransferUrl(req.url);
    const unityResponse = await forwardDirectToUnity(transfer);
    sendJson(req, res, 202, {
      accepted: true,
      unity: unityResponse,
      transfer: {
        assetId: transfer.assetId,
        fileName: transfer.fileName,
      },
    });
  } catch (error) {
    sendJson(req, res, 502, {
      accepted: false,
      error: error.message,
    });
  }
}

const server = http.createServer((req, res) => {
  const url = new URL(req.url, `http://127.0.0.1:${bridgePort}`);

  if (req.method === "OPTIONS") {
    res.writeHead(204, corsHeaders(req));
    res.end();
    return;
  }

  if (req.method === "GET" && url.pathname === "/health") {
    sendJson(req, res, 200, { ok: true });
    return;
  }

  if (req.method === "GET" && url.pathname === "/transfer") {
    if (!legacyRoutesEnabled) {
      sendJson(req, res, 403, { accepted: false, error: "legacy_routes_disabled" });
      return;
    }
    handleTransfer(req, res);
    return;
  }

  if (req.method === "GET" && url.pathname === "/transfer-direct") {
    if (!legacyRoutesEnabled) {
      sendJson(req, res, 403, { accepted: false, error: "legacy_routes_disabled" });
      return;
    }
    handleDirectTransfer(req, res);
    return;
  }

  sendJson(req, res, 404, { error: "not_found" });
});

if (process.argv[2] && process.argv[2].startsWith("dccbridge://transfer-direct")) {
  if (!legacyRoutesEnabled) {
    console.error("Legacy routes are disabled.");
    process.exit(2);
  }
  const transfer = parseDirectTransferUrl(process.argv[2]);
  forwardDirectToUnity(transfer)
    .then(() => {
      console.log("Direct transfer forwarded to Unity.");
      process.exit(0);
    })
    .catch((error) => {
      console.error(error.message);
      process.exit(1);
    });
} else if (process.argv[2] && (process.argv[2].startsWith("dccbridge://") || process.argv[2].startsWith("seele-art-unity://import"))) {
  if (process.argv[2].startsWith("dccbridge://") && !legacyRoutesEnabled) {
    console.error("Legacy routes are disabled.");
    process.exit(2);
  }
  const transfer = parseTransferUrl(process.argv[2]);
  forwardToUnity(transfer)
    .then(() => {
      console.log("Transfer forwarded to Unity.");
      process.exit(0);
    })
    .catch((error) => {
      console.error(error.message);
      process.exit(1);
    });
} else {
  server.listen(bridgePort, "127.0.0.1", () => {
    console.log(`Seele Desktop Bridge listening at http://127.0.0.1:${bridgePort}`);
    console.log(`Forwarding imports to Unity at http://127.0.0.1:${unityPort}`);
  });
}
