# BackWave.Pro.Dashboard

The dashboard surfaces for [BackWave Pro](https://backwave.app). Installing this package adds two surfaces
to the BackWave dashboard. The base dashboard alone shows neither; they appear because this package is present.

- **Workflows**: a workflow list and a live dependency-graph view. Nodes light up as jobs run, succeed,
  fail, or cancel. This surface shows as soon as the package is installed.
- **Agent runs**: a list of BackWave Agents runs with counts and active controls, and a page for each run
  with its graph, steps, timeline, state, audit, controls, and child runs. Forms on these pages approve,
  quarantine, pause, drain, or cancel a run. These pages deny by default: they show only after you allow
  them with `AuthorizeViewAgents`, and the BackWave Pro gates set in `UseAgents` decide what each page reads.

> **Licensing.** Free to use for organizations under **$1M USD in annual revenue**; a license is required
> above that. Like the rest of Pro, it soft-fails, so an unlicensed host still renders the surface with a
> one-line notice. See the included EULA for terms.

```csharp
using BackWave.Pro;
using BackWave.Pro.Dashboard;

// Register after AddBackWavePro so the evaluated license is available to the dashboard surfaces.
builder.Services.AddBackWavePro(builder.Configuration["BackWave:ProLicense"]);
builder.Services.AddAntiforgery();
builder.Services.AddBackWaveProDashboard(agents =>
{
    // Without this, the Agent runs pages answer Not Found and every Agents action is refused.
    agents.AuthorizeViewAgents = http => ValueTask.FromResult<AgentViewAccess?>(
        http.User.IsInRole("ops") ? AgentViewAccess.Everything : null);
    agents.AuthorizeAgentAction = (http, action) => ValueTask.FromResult(http.User.IsInRole("ops"));
});

var app = builder.Build();
app.UseBackWaveDashboard("/backwave"); // the Workflows and Agent runs entries now appear here
```

Call `AddBackWaveProDashboard()` with no callback to add only the Workflows surface.

Requires **BackWave.Dashboard** (the host dashboard) and **BackWave.Pro** (Workflows and Agents). Full
documentation: https://backwave.app
