## lean-ctx

Always use `lean-ctx` first when reading, searching, reasoning about, or editing files in this workspace so token usage stays minimal and focused.

Rules:
- Prefer `lean-ctx` MCP tools (`ctx_compose`, `ctx_read` with `mode: "map"` / `"signatures"` / `"lines:N-M"`, `ctx_search`, `ctx_callgraph`, `ctx_tree`) or the `lean-ctx` CLI (`lean-ctx read <file> --mode map`) BEFORE reading raw files directly.
- Start with `ctx_read` in `map` or `signatures` mode to inspect file structure and line ranges, then fetch only the exact line windows needed before editing.
- Combine with `graphify query` for cross-file architecture discovery, and rebuild the project graph (`lean-ctx graph build .`) after structural changes.
