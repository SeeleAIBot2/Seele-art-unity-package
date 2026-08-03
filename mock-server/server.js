const crypto = require("crypto");
const fs = require("fs");
const http = require("http");
const path = require("path");
const { URL } = require("url");

const port = Number(process.env.SEELE_MOCK_PORT || 8787);
const rootDir = __dirname;
const filesDir = path.join(rootDir, "files");
const assetId = process.env.SEELE_MOCK_ASSET_ID || "test-model";
const revision = Number(process.env.SEELE_MOCK_REVISION || 1);
const numericAssetId = Number(process.env.SEELE_MOCK_NUMERIC_ASSET_ID || 1);
const transferId = process.env.SEELE_MOCK_TRANSFER_ID || "tr_local_test";

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload, null, 2);
  res.writeHead(statusCode, {
    "content-type": "application/json; charset=utf-8",
    "content-length": Buffer.byteLength(body),
  });
  res.end(body);
}

function sha256(filePath) {
  return crypto.createHash("sha256").update(fs.readFileSync(filePath)).digest("hex");
}

function contentType(filePath) {
  const ext = path.extname(filePath).toLowerCase();
  if (ext === ".fbx") return "application/octet-stream";
  if (ext === ".png") return "image/png";
  if (ext === ".jpg" || ext === ".jpeg") return "image/jpeg";
  if (ext === ".tga") return "image/x-tga";
  return "application/octet-stream";
}

function listFilesRecursive(dir) {
  if (!fs.existsSync(dir)) return [];

  return fs.readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const fullPath = path.join(dir, entry.name);
    if (entry.isDirectory()) return listFilesRecursive(fullPath);
    if (entry.name === ".gitkeep" || entry.name.endsWith(".meta")) return [];
    return [fullPath];
  });
}

function buildManifest(req) {
  const host = req.headers.host || `127.0.0.1:${port}`;
  const files = listFilesRecursive(filesDir).map((filePath) => {
    const relative = path.relative(filesDir, filePath).replaceAll("\\", "/");
    const type = path.extname(relative).toLowerCase() === ".fbx" ? "model" : "texture";
    return {
      type,
      name: relative,
      url: `http://${host}/files/${encodeURIComponent(relative).replace(/%2F/g, "/")}`,
      sha256: sha256(filePath),
    };
  });

  return {
    asset_id: assetId,
    revision,
    format: "fbx",
    unit: "meter",
    up_axis: "Y",
    files,
    materials: [],
  };
}

function buildTransferManifest(req, requestedAssetId = numericAssetId) {
  const host = req.headers.host || `127.0.0.1:${port}`;
  const files = listFilesRecursive(filesDir).map((filePath) => {
    const relative = path.relative(filesDir, filePath).replaceAll("\\", "/");
    const isModel = path.extname(relative).toLowerCase() === ".fbx";
    return {
      id: isModel ? "model-0" : `texture-${crypto.createHash("sha1").update(relative).digest("hex").slice(0, 8)}`,
      kind: isModel ? "FBX" : "TEXTURE",
      path: relative,
      downloadUrl: `http://${host}/files/${encodeURIComponent(relative).replace(/%2F/g, "/")}`,
      contentType: contentType(filePath),
      sha256: sha256(filePath),
      sizeBytes: fs.statSync(filePath).size,
    };
  });
  return {
    version: "unity-transfer.v1",
    transferId,
    assetId: requestedAssetId,
    coordinateSystem: "right-handed-y-up",
    unitScaleMeters: 1,
    createdAt: new Date(Date.now() - 60_000).toISOString(),
    expiresAt: new Date(Date.now() + 60 * 60_000).toISOString(),
    files,
    materials: [],
  };
}

function readJson(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    req.on("data", (chunk) => {
      size += chunk.length;
      if (size > 64 * 1024) {
        reject(new Error("request_too_large"));
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on("end", () => {
      try { resolve(JSON.parse(Buffer.concat(chunks).toString("utf8") || "{}")); }
      catch (error) { reject(error); }
    });
    req.on("error", reject);
  });
}

function serveFile(res, pathname) {
  const relative = decodeURIComponent(pathname.replace(/^\/files\//, ""));
  const fullPath = path.resolve(filesDir, relative);
  const filesRoot = path.resolve(filesDir) + path.sep;

  if (!fullPath.startsWith(filesRoot) || !fs.existsSync(fullPath) || !fs.statSync(fullPath).isFile()) {
    sendJson(res, 404, { error: "file_not_found" });
    return;
  }

  res.writeHead(200, { "content-type": contentType(fullPath) });
  fs.createReadStream(fullPath).pipe(res);
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, `http://${req.headers.host}`);

  if (req.method === "POST" && url.pathname === "/api/v1/app/workspace/unity-transfers") {
    try {
      const body = await readJson(req);
      const requestedAssetId = Number(body.assetId || numericAssetId);
      const requestedCanvasId = typeof body.canvasId === "string" && body.canvasId.trim() ? body.canvasId.trim() : null;
      sendJson(res, 202, {
        ok: true,
        data: { transferId, assetId: requestedAssetId, canvasId: requestedCanvasId, status: "READY", progress: 100, manifest: buildTransferManifest(req, requestedAssetId) },
        error: null,
      });
    } catch {
      sendJson(res, 400, { ok: false, data: null, error: { code: "INVALID_JSON", message: "Invalid request body" } });
    }
    return;
  }

  if (req.method === "GET" && url.pathname === `/api/v1/app/workspace/unity-transfers/${transferId}`) {
    sendJson(res, 200, {
      ok: true,
      data: { transferId, assetId: numericAssetId, status: "READY", progress: 100, manifest: buildTransferManifest(req) },
      error: null,
    });
    return;
  }

  if (req.method === "GET" && url.pathname === `/v1/assets/${assetId}/export`) {
    if (url.searchParams.get("target") !== "unity") {
      sendJson(res, 400, { error: "target_must_be_unity" });
      return;
    }

    sendJson(res, 200, buildManifest(req));
    return;
  }

  if (req.method === "GET" && url.pathname.startsWith("/files/")) {
    serveFile(res, url.pathname);
    return;
  }

  sendJson(res, 404, { error: "not_found" });
});

server.listen(port, "127.0.0.1", () => {
  console.log(`Seele mock server listening at http://127.0.0.1:${port}`);
  console.log(`Put a .fbx file and optional textures in ${filesDir}`);
});
