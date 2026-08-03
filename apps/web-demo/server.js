const http = require("http");
const fs = require("fs");
const path = require("path");

const port = Number(process.env.SEELE_WEB_DEMO_PORT || 8088);
const publicDir = path.join(__dirname, "public");

function contentType(filePath) {
  const ext = path.extname(filePath).toLowerCase();
  if (ext === ".html") return "text/html; charset=utf-8";
  if (ext === ".css") return "text/css; charset=utf-8";
  if (ext === ".js") return "application/javascript; charset=utf-8";
  return "application/octet-stream";
}

const server = http.createServer((req, res) => {
  const requestPath = req.url === "/" ? "/index.html" : req.url;
  const filePath = path.resolve(publicDir, "." + requestPath);
  const rootPath = path.resolve(publicDir) + path.sep;

  if (!filePath.startsWith(rootPath) || !fs.existsSync(filePath) || !fs.statSync(filePath).isFile()) {
    res.writeHead(404, { "content-type": "text/plain; charset=utf-8" });
    res.end("Not found");
    return;
  }

  res.writeHead(200, { "content-type": contentType(filePath) });
  fs.createReadStream(filePath).pipe(res);
});

server.listen(port, "127.0.0.1", () => {
  console.log(`Seele web demo listening at http://127.0.0.1:${port}`);
});
