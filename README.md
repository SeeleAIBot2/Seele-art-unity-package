# Seele Art Unity

Unity Package Manager plugin for importing `unity-transfer.v1` payloads into a Unity project.

## Install

1. Open Unity Package Manager.
2. Select `+` > `Add package from disk`.
3. Select this repository's `package.json`.
4. Keep the Unity project open and click **Import to Unity** in Seele Workspace.

The local bridge starts automatically. `Seele > Bridge` opens a status window for checking bridge availability, cancelling an active import, and opening imported assets. After a successful import, the generated Prefab is added to the current scene and selected.

## Workspace Transfer v1

The Workspace Web/backend flow creates and queries transfers, then sends the complete `READY` task envelope to the Unity local bridge. Unity does not need an API base or a Web login token for this flow.

The manifest must use `version: "unity-transfer.v1"` and contain exactly one `kind: "FBX"` payload. Material texture fields reference `files[].id`. Payload paths must be forward-slash relative paths; absolute paths, drive paths, `..`, and backslashes are rejected. `downloadUrl` is consumed as the opaque URL supplied by the backend and is never joined with an API base.

`assetId`, `sha256`, and `sizeBytes` are optional. Supplied hashes and sizes are enforced. Direct Workspace transfers without an asset ID use a stable transfer-specific destination; asset-backed transfers use `Assets/Seele/{assetId}`.

Unity 2021.3 does not provide a verified built-in WebP importer, so Workspace must transcode WebP textures to PNG, JPG, TGA, EXR, or HDR before creating the transfer.

## Browser-to-Unity Bridge

The plugin listens only on:

```text
http://127.0.0.1:9877
```

The Workspace client sends the complete `READY` envelope to:

```http
POST /import-transfer HTTP/1.1
Host: 127.0.0.1:9877
Origin: https://workspace.example.com
Content-Type: application/json

{"ok":true,"data":{"transferId":"tr_123","status":"READY","manifest":{...}}}
```

The bridge supports browser `OPTIONS` preflight, including Private Network Access. It accepts the official production Workspace origin `https://www.seeles.ai`, exact locally configured HTTPS origins, and loopback origins used for local development. Unknown HTTPS origins, feature/test/admin origins, wildcards, credentials, paths, query strings, and fragments are rejected.

For an approved non-production Workspace, open **Project Settings > Seele Bridge** and add its exact public origin under **Additional Allowed Workspace Origins**. These overrides are stored in local `EditorPrefs`, default to empty, and are not committed with the Unity project.

For local Web development, loopback HTTP origins such as `http://127.0.0.1:3000` are accepted automatically. Non-loopback HTTP is never accepted.

## Optional legacy API client

The Workspace-to-Unity local bridge does not use an API base. Code that directly uses `SeeleApiClient` must explicitly provide a valid HTTPS API origin, or configure **Optional Legacy API Base** in **Project Settings > Seele Bridge** and call `SeeleApiClient.CreateFromLocalSettings(...)`. Loopback HTTP is allowed for local development only.

No API base is configured by default; legacy/API operations fail closed when it is absent or invalid. Local settings are stored outside the project. Do not store access tokens or other secrets in project files.

See `docs/online-flow.md` for the transfer sequence and security boundaries.
