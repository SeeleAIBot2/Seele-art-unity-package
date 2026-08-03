# Seele-art-unity

Unity Package Manager plugin for importing `unity-transfer.v1` payloads into a Unity project.

## Install

1. Open Unity Package Manager.
2. Select `+` > `Add package from disk`.
3. Select this repository's `package.json`.
4. Keep the Unity project open and click **Import to Unity** on Seele Web. After a successful import, the generated Prefab is automatically added to the current scene and selected.

The local bridge starts automatically. `Seele > Bridge` in Unity's top menu opens an optional status window for checking bridge availability, cancelling an active import, and opening imported assets; users do not enter API URLs, tokens, or transfer IDs.

## Workspace Transfer v1

The Web/backend flow may create and query transfers through:

```text
POST /api/v1/app/workspace/unity-transfers
GET  /api/v1/app/workspace/unity-transfers/{transferId}
```

Create uses `{ "assetId": <number>, "canvasId": <optional opaque string> }` and returns HTTP 202. Query returns HTTP 200. Both endpoints use the `{ok,data,error}` envelope. The Web client, rather than the Unity browser bridge, is responsible for obtaining the final READY envelope.

The Unity POST bridge imports only a `READY` transfer. Transfer identities must match before import; asset identities are compared whenever both task and Manifest provide them. No Web login token is sent to or retained by this bridge flow.

Manifest v1 uses this shape:

```json
{
  "version": "unity-transfer.v1",
  "transferId": "tr_123",
  "assetId": 123,
  "coordinateSystem": "right-handed-y-up",
  "unitScaleMeters": 1.0,
  "files": [
    {
      "id": "model-0",
      "kind": "FBX",
      "path": "model/Crate.fbx",
      "downloadUrl": "https://signed.example.com/Crate.fbx",
      "contentType": "application/octet-stream",
      "sha256": null,
      "sizeBytes": null
    }
  ],
  "materials": [
    {
      "name": "CrateBody",
      "shader": "PBR",
      "textures": {
        "baseColor": "texture-base-color",
        "normal": "texture-normal",
        "metallic": "texture-metallic",
        "roughness": "texture-roughness",
        "emission": null,
        "occlusion": null
      }
    }
  ]
}
```

Manifest `assetId` is optional for direct Workspace transfers. Such transfers use a stable `Assets/Seele/Transfer_<transfer-hash>` destination; asset-backed transfers use `Assets/Seele/{assetId}`. `sha256` and `sizeBytes` are optional. When supplied, the plugin verifies them. Payloads are downloaded into a transfer-specific staging folder, imported there, and committed only after the FBX, textures, materials, and prefab succeed. Existing plugin-owned assets are kept as a backup until commit completes.

Expired Manifests are rejected during contract validation. Embedded FBX texture extraction records Unity's `ExtractTextures` result; when the FBX contains embedded texture references but extraction fails or creates no texture assets, the import reports `EMBEDDED_TEXTURE_EXTRACTION_FAILED` instead of a false full success.

Material texture fields reference `files[].id`, not payload paths. Unity 2021.3 does not provide a verified built-in WebP importer, so Workspace must transcode WebP textures to PNG, JPG, TGA, EXR, or HDR before creating the transfer.

The manifest must contain exactly one `kind: "FBX"` payload. Payload paths must be forward-slash relative paths; absolute paths, drive paths, `..`, and backslashes are rejected. `downloadUrl` is consumed as the opaque URL supplied by the backend and is never joined with another base URL.

Material binding currently uses an exact, case-sensitive match between the manifest material name and one FBX material slot. Missing or ambiguous matches produce a warning rather than a guessed binding.

Standalone textures are imported before the FBX. The importer then asks Unity's `ModelImporter` to extract embedded FBX textures, reimports the model, applies manifest materials, and checks the saved prefab. The result is `SUCCESS`, `SUCCESS_WITH_TEXTURE_WARNING`, or `FAILED`; imported texture payloads that remain unbound produce `SUCCESS_WITH_TEXTURE_WARNING` rather than a false full success.

When the Manifest has no explicit description for an FBX material, the importer copies that embedded material into `Materials/`, preserves its extracted texture references, registers a `ModelImporter` remap, and reimports the FBX. Explicit Manifest materials always take priority over this fallback.

## Browser-to-Unity Bridge

The Unity plugin listens only on:

```text
http://127.0.0.1:9877
```

The Web client sends the complete READY task envelope directly to Unity:

```http
POST /import-transfer HTTP/1.1
Host: 127.0.0.1:9877
Origin: https://code4agent-feature-web-asset-generate-tab.seele.chat
Content-Type: application/json

{"ok":true,"data":{"transferId":"tr_123","status":"READY","manifest":{...}}}
```

The endpoint supports browser `OPTIONS` preflight, including Private Network Access. It accepts only the exact feature Web origin above and loopback origins used for local development. The task must be `READY`, and its transfer identity must match the Manifest. Query parameters, Web login tokens, and direct file URLs are not accepted. Unity consumes the opaque short-lived URLs already present in the Manifest and does not query Workspace for this bridge flow.

## Legacy Local MVP

The old mock server and Node demo remain available for isolated local development, but their legacy GET/deep-link flow is not part of the production browser bridge:

```powershell
node .\mock-server\server.js
node .\apps\desktop-bridge\bridge.js
```

```text
http://127.0.0.1:8765/transfer?assetId=test-model&backendUrl=http%3A%2F%2F127.0.0.1%3A8787
```

The Unity receiver does not expose `/import` or `/import-direct`.

See `docs/online-flow.md` for the production transfer sequence and security boundaries.
