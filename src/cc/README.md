# OpenMonoAgent.ai Control Panel

This folder is the home of the Control Panel. `OpenMono.Panel` is the class library (state, model, project, health, jobs). `client/` is the Vite app. `npm run build` in `client/` writes the page into `OpenMono.Panel/wwwroot`, which the agent serves when it is started with `--panel`.

| File | What it is |
|---|---|
| [control-panel-plan.md](control-panel-plan.md) | Product design: who it is for, why ACP stays the chat API, what to take from Agent Canvas, security posture |
| [PLAN.md](PLAN.md) | Build plan: folder layout, agent changes, command wrapper, pairing, packaging, tests, tasks |
| [api.md](api.md) | HTTP contract the panel uses, including the ACP routes that already exist |
| [screens.md](screens.md) | Every MVP screen and the states it can be in |
| [REVIEW-NOTES.md](REVIEW-NOTES.md) | Where the plan disagreed with review commit `21301d0`, and which side won |

Paths such as `docs/DEPLOYMENT-MODES.md` in these files are from the repository root.
