# Narrator configuration changes

- When a change affects configuration, including defaults or text-processing rules, update `src\Narrator.App\config.example.json` and apply the corresponding changes to `dist\config.json` in the same task if it exists.
  Do not create a missing runtime configuration or replace it wholesale with the template.
- Preserve local `azureSpeech.resources` credentials and unrelated overrides.
  Keep placeholder keys in templates and documentation, and never print or commit live credentials.
- Keep the example in `docs\design.md` and the published `dist\config.example.json` (if present) in sync with the source template.
- Before finishing, verify that the affected settings agree across the applicable files without exposing secrets.
