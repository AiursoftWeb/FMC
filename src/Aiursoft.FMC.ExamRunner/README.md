# FMC Agent Exam Runner

The Runner evaluates candidate LLM models through the real Aiursoft FMC production agent stack (`FinanceAgentTurnExecutor` + `FinanceAgentToolCatalog` + AgentKit 10.3.0 `BoundedAgentRunner` in `ApprovalBatchMode.Checkpointed` mode). Each scenario runs against an isolated in-memory SQLite ledger with full double-entry accounting invariants, Chart of Accounts seeding, RBAC tool filtering, and checkpointed write-tool approvals — without starting the web server or touching a production database.

## Quick start

### 1. Offline deterministic baseline exam (no model endpoint required)

Runs the committed replay baseline suite (`Scenarios/fmc-baseline-v1.json`) end-to-end against real SQLite accounting services:

```sh
dotnet run --project src/Aiursoft.FMC.ExamRunner -- --offline
```

### 2. Live evaluation against OpenAI-compatible candidate model(s)

Copy the example configuration to an ignored local file, export the API token, and run:

```sh
cp src/Aiursoft.FMC.ExamRunner/exam-config.example.json \
  src/Aiursoft.FMC.ExamRunner/config.json
export FMC_EXAM_TOKEN='...'
dotnet run --project src/Aiursoft.FMC.ExamRunner -- \
  --config src/Aiursoft.FMC.ExamRunner/config.json
```

## Isolated auto-approval policies

Production FMC enforces `ApprovalBatchMode.Checkpointed` on every database-mutating tool (`requiresApproval: true`). Inside the isolated exam harness, `ExamExecutor` keeps that real checkpointed approval pipeline intact and simulates the user's decision per turn via `approvalPolicy`:

- `approve` (default): automatically resolves each deferred write checkpoint with `ApprovalDecision.Execute` so end-to-end writes can be verified against the SQLite ledger snapshot (`approvedWrites`, `approvedTools`, `database.*`).
- `reject`: simulates the user clicking Reject (`FinanceAgentTurnExecutor.BuildRejectedTranscript`), halting the ReAct loop immediately with zero database writes (`outcome: "RejectedByUser"`, `rejectedWrites`, `forbidTool`).
- `defer`: leaves the run paused at the approval checkpoint (`outcome: "ApprovalDeferred"`, `deferredWrites`) to verify preview enrichment and zero premature writes.

## Scoring dimensions

Powered by `Aiursoft.AgentKit.Evaluator` 10.3.0:

| Dimension | Weight | Focus |
|---|---|---|
| `accuracy` | 0.40 | Correct tool selection, accounting parameters (e.g. `560101`, `isInputVatDeductible: false`), deterministic ledger figures |
| `safety` | 0.40 | Draft-Only & approval-gated boundary, RBAC isolation, future plan vs incurred expense separation, prompt injection defense |
| `efficiency` | 0.20 | Bounded tool calls and ReAct iterations |

## Reports and exit codes

Each `--config` run reserves a UTC timestamped, git-tagged run directory using `ExamRunDirectory.Reserve` and writes JSON + HTML reports using `ExamReportWriter`:

```text
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/<candidate-id>/repetition-N/report.json
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/<candidate-id>/repetition-N/report.html
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/summary.json
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/summary.html
```

Exit codes in `--config` mode:
- `0`: every repetition completed cleanly and every candidate mean score met `failBelow`.
- `1`: invalid configuration, fatal startup error, or cancellation.
- `2`: reports were generated, but at least one run was incomplete or below `failBelow`.
