# Workspace Unity Transfer v1

## Transfer sequence

```text
Seele Workspace
  -> creates a Workspace Unity transfer
  -> returns a READY task envelope containing manifest.version == unity-transfer.v1
Workspace Web client
  -> POSTs the complete envelope to 127.0.0.1:9877/import-transfer
Unity Editor plugin
  -> validates the exact browser origin, ok=true, READY status, and task/manifest identity
  -> imports the supplied Manifest without querying Workspace
  -> stages, verifies, imports, and commits the asset
```

The browser bridge accepts only a `READY` task. Other task states are rejected. This primary flow does not require an API base in Unity.

## Origin configuration

The package trusts the official production Workspace origin `https://www.seeles.ai`. Approved non-production Workspace origins must be added explicitly in **Project Settings > Seele Bridge > Additional Allowed Workspace Origins**. Settings are machine-local `EditorPrefs`, default to empty, and are not stored in the project or package.

Loopback HTTP/HTTPS origins are accepted for local Web development. Other HTTP origins are rejected. Feature/test/admin origins are not built in. Wildcards, arbitrary HTTPS origins, credentials, paths, query strings, and fragments are not allowed. Invalid configured entries are ignored by the receiver and rejected by the settings UI.

## Security boundaries

- The browser sends short-lived opaque download URLs inside the Manifest; it sends no Web login token.
- CORS allows only the official production origin, exact locally configured HTTPS origins, and loopback development origins.
- Private Network Access preflight is supported; `/import-transfer` accepts only `OPTIONS` and JSON `POST` without query parameters.
- API and download errors log only HTTP method plus origin/path; URL query and userinfo are removed.
- Production API and download URLs require HTTPS. Loopback HTTP is allowed only for local development.
- Payload paths must be relative, remain below the staging root, and must not traverse a symlink or Windows reparse point.
- Downloads have cancellation, timeout, single-file, and total-size limits.
- Supplied `sha256` and `sizeBytes` values are enforced.
- Material texture semantics reference `files[].id`; payload paths are used only for safe staging output.
- WebP is rejected with `WEBP_NOT_SUPPORTED`; Workspace must transcode it before transfer creation.
- An existing asset is replaced only when its ownership marker matches the same numeric asset ID.

## Import transaction

1. Create a deterministic transfer staging folder under `Assets/Seele/`.
2. Write an `IN_PROGRESS` ownership marker.
3. Download and validate the payload.
4. Import the FBX and textures, build materials, and save the prefab.
5. Change the marker to `COMPLETED`.
6. Move the previous plugin-owned target to a backup.
7. Move staging to the final target.
8. Delete the backup after a successful commit; restore it if commit fails.

Material assignment uses an exact, case-sensitive match against the FBX material slot name. The v1 backend does not provide renderer/submesh bindings, so the plugin does not guess when a match is missing or ambiguous.

## Optional legacy API configuration

Legacy/API client calls are disabled by default. They require an explicitly configured HTTPS API origin, or loopback HTTP for local development. The local setting is available under **Project Settings > Seele Bridge > Optional Legacy API Base** and is stored in `EditorPrefs`; access tokens must not be stored in project files.

The production Unity receiver does not expose `/import`, `/import-direct`, or the old GET `/import-transfer?transferId=...` route.
