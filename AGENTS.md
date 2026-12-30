# Narrator development

## Build and restart

For changes that affect the running application, follow this workflow by default as part of the same task:

1. If this checkout's `dist\Narrator.exe` is running in the current Windows session, stop it and wait for it to exit.
   Verify the full executable path and target the specific PID, never the process name, to avoid stopping Windows Narrator.
2. Publish the single-file self-contained Windows x64 Release build from the repository root, preserving `dist\config.json`:

   ```powershell
   dotnet publish src\Narrator.App\Narrator.App.csproj -c Release -r win-x64 -o dist
   ```

3. Only after a successful publish, restart the instance you stopped using `dist\Narrator.exe` with `dist\` as its working directory.
   Confirm the new process stays running and writes a fresh `Narrator started.` entry to `dist\narrator.log`.

## Configuration changes

- When a change affects configuration, including defaults or text-processing rules, update `src\Narrator.App\config.example.json` and apply the corresponding changes to `dist\config.json` in the same task if it exists.
  Do not create a missing runtime configuration or replace it wholesale with the template.
- Preserve local `azureSpeech.resources` credentials and unrelated overrides.
  Keep placeholder keys in templates and documentation, and never print or commit live credentials.
- Keep the example in `docs\design.md` and the published `dist\config.example.json` (if present) in sync with the source template.
- Before finishing, verify that the affected settings agree across the applicable files without exposing secrets.
