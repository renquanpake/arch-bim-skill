# Claude Desktop bundle

The release asset `revit-model-mcp-<version>.mcpb` registers the Python MCP server in Claude Desktop and presents its connection and privacy settings.

## Manifest

The manifest follows [MCPB 0.3](https://github.com/anthropics/mcpb/blob/main/MANIFEST.md).

## Build

```bash
npx --yes @anthropic-ai/mcpb@2.1.2 validate bundle/manifest.json
npx --yes @anthropic-ai/mcpb@2.1.2 pack bundle /tmp/revit-model-mcp.mcpb
```

## Verification

GitHub build provenance attestations are available for releases built after provenance was enabled. Verify with:

```bash
gh attestation verify revit-model-mcp-<version>.mcpb --owner renquanpake
```

Confirm that the verified repository is `renquanpake/arch-bim-skill` and the signer workflow is `.github/workflows/release.yml`.

See [download verification](../docs/security.md#verify-downloads) for provenance boundaries and MSI verification.