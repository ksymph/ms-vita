# Documentation

Facts only: no run histories, no dated narratives. Every fact has one owner — change it there.

| Doc | Read it when |
|---|---|
| [setup.md](setup.md) | preparing a development host: Wine prefix, Unity, Sony SDK, external tools |
| [build.md](build.md) | building: profiles, stages, outputs, packaging, distribution, environment knobs |
| [port-reference.md](port-reference.md) | changing an IL patch, shim surface, asset rule, scene rule or packaging gate |
| [testing.md](testing.md) | running a device session, judging a regression, running the soak |
| [input-mapping.md](input-mapping.md) | touching input, glyphs, touch or rebinding |
| [player-differences.md](player-differences.md) | describing what the port changes for a player |
| [debug-notes.md](debug-notes.md) | triaging a crash dump; technical notes parked for the future debug system |
| [playbook.md](playbook.md) | starting another Unity → Vita port (not needed to build this one) |

## Conventions

- Commands run from the repo root (`ms-vita/`). `python3 build.py <stage>` is the entry point.
- The repo is one of four sibling directories: `development/` (license-restricted inputs),
  `ms-vita/` (this repo), `Monster Sanctuary/` (the owned PC copy) and `archive/` (local-only
  evidence and superseded material). Generated output goes to `ms-vita/out/` (gitignored).
- `docs/` is the source of truth for this project; `AGENTS.md` is the short operational contract and
  links here instead of repeating facts.
