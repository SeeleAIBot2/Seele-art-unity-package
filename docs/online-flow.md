# Workspace Unity Transfer v1

## Production sequence

```text
Seele Workspace
  -> creates a Workspace Unity transfer
  -> returns a READY task envelope containing manifest.version == unity-transfer.v1
Seele Web
  -> POSTs the complete envelope to 127.0.0.1:9877/import-transfer
Unity Editor plugin
  -> validates ok=true, READY status, and matching task/manifest identity
  -> imports the supplied Manifest without querying Workspace
  -> stages, verifies, imports, and commits Assets/Seele/{assetId}
```

The browser bridge accepts only a `READY` task. Other task states are rejected.

## Security boundaries

- The browser sends the short-lived opaque download URLs inside the Manifest; it sends no Web login token.
- CORS allows only the configured Seele feature origin and loopback development origins.
- Private Network Access preflight is supported; `/import-transfer` accepts only `OPTIONS` and JSON `POST` without query parameters.
- API and download errors log only HTTP method plus origin/path; URL query and userinfo are removed.
- Production API and download URLs require HTTPS. Loopback HTTP is allowed only for local development.
- Payload paths must be relative, remain below the staging root, and must not traverse a symlink or Windows reparse point.
- Downloads have cancellation, timeout, single-file, and total-size limits.
- `sha256` and `sizeBytes` are optional contract fields. Supplied values are enforced.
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

## Legacy routes

The production Unity receiver does not expose `/import`, `/import-direct`, or the old GET `/import-transfer?transferId=...` route.
