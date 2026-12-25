# Security

revit-model-mcp is a local, user-space tool. It runs on the same machine as Revit and does not phone home.

## Threat model

- **Local pipe** (`\\.\pipe\RevitModelMcp.<pid>`): Windows ACL restricts access to the user who runs Revit.
- **HTTP** (optional, off by default): binds to loopback, authenticates with a per-user 32-byte bearer token stored in `settings.json` with a user-only ACL. `/health` needs no token.
- **SSH file channel**: uses the user's existing SSH configuration; stores no credentials.

## Confirmation tokens

Irreversible or file-overwriting calls (save, sync, delete >500 elements, link removal, overwriting exports, C# execution) require a single-use, five-minute confirmation token bound to the command, document state and arguments. The first call changes nothing and returns `needsConfirmation` + `confirmationText` + `confirmToken`. The client must show the text and retry with the token only after explicit user agreement.

## Code execution

`revit_execute_code` compiles and runs C# with the Revit user's rights. It is not sandboxed. Controls: refused in read-only mode, confirmation token bound to code hash, `transaction="none"` refused by default, machine policy can disable the tool entirely.

## Read-only mode

Either the workstation `read-only` file or `REVIT_MCP_READ_ONLY=1` refuses all write actions. Use for unattended runs.

## Reporting

Report vulnerabilities through GitHub's private security advisory form for this repository.