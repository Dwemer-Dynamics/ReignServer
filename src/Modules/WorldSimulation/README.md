# WorldSimulation module (server)

The simulated world around the player: world history (ingest, timelines, queries, verification, retention and
compaction), the World Test passive campaign observatory and its telemetry rollups, campaign commands (the
LLM-judged world actions and their test harness), social events and approaches, generated wilderness variety,
arrests and dialogue marriage actions. It also hosts the live interaction test control plane.

> Checked against the source on 2026-11-17. [ARCHITECTURE.md](../../../docs/ARCHITECTURE.md) describes the whole server
> and the restructuring direction. The world-history contract is documented in the client repository
> (`Reign/docs/WorldHistory.md`).

## Main files

- World history: `History/WorldHistory.cs`, `History/WorldHistoryClaimEvidence.cs`, `History/WorldHistoryRetention.cs`,
  `History/WorldHistoryCompactionWorker.cs`.
- World Test: `WorldTesting/WorldTest.cs` (with its `WorldTesting/WorldTest.Domains.cs` and `WorldTesting/WorldTest.Pipeline.cs` partials), `WorldTesting/WorldTestReadiness.cs`, `WorldTesting/WorldTestReports.cs`, `WorldTesting/WorldTestTelemetry.cs`,
  `WorldTesting/WorldTestRollupWorker.cs` (started by `RunServer`).
- Campaign commands and actions: `Commands/CampaignCommandSystem.cs`, `Commands/DialogueActionAuthority.cs`,
  `Commands/DialogueMarriageActions.cs`, `Commands/ArrestSystem.cs` (its `/arrests/*` routes are registered in `WorldSimulationRoutes.cs`).
- Social events: `Events/SocialEventTurns.cs`, `Events/SocialEventApproaches.cs`, `Events/GeneratedWildernessVariety.cs`. The start,
  respond, resolve and history routes for social events are in `Dialogue/Conversation/Turns/EventConversations.cs` (`DialogueService`).
- `LiveTesting/LiveInteractionTest.cs`: the server side of the live in-game test harness (`/tests/live/*`), driven by
  `tests/ReignLiveTest`. Split verbatim into `LiveTesting/LiveInteractionTest.Assertions.cs`, `.Evidence.cs`, `.Lifecycle.cs`,
  `.SelfChecks.cs` (`RunLiveInteractionTestSelfTests`) and `.State.cs` partial files.

## Service class

The module's `Program` partials are now `internal static partial class WorldSimulationService` in their existing
files. It calls `Program` members with an explicit `Program.` qualifier, and `Program` and the other modules call it
as `WorldSimulationService.X`; the members used across that boundary are `internal`.
`WorldSimulationRoutes.cs` (an `internal static` route class called from `Platform/RouteTable.cs`) registers the service handlers. Dialogue,
Relationships, Reputation and Platform call into it for world history, campaign commands, arrests and the world test.
Its static state (the world history claim cache and lock, world test telemetry) lives in `WorldSimulationService`. The
self-tests listed below are `WorldSimulationService` members.

## Routes

`/world-history/ingest-batch`, `/world-history/timeline/open`, `GET /world-history/query`,
`GET /world-history/event/*`, `GET /world-history/correlation/*`, `/world-history/verify`,
`GET /world-history/export`, `/world-test/heartbeat`, `GET /world-test/campaigns|overview|export|details|checkpoints|comparison`,
`/events/social/approaches/roll`, `/events/social/turn`, `/events/social/turn-plan`, `/campaign-commands/report`,
`/campaign-commands/judge`, `/arrests/case/apply`, `/arrests/evidence/evaluate`.

Test routes: `/world-history/tests`, `GET /world-test/tests`, `/arrests/test/contracts`, `/tests/live/*` (arm,
runtime, target search, run start/pause/resume/cancel/status/report, command enqueue, game heartbeat/poll/ack/result),
`/tests/campaign-command/*` (manifest, prepare, save verify, profile result, status, report, replay, resume, cancel,
execution, readiness).

## Tables

- `EnsureWorldHistorySchema` (run for every campaign on its first connection): `world_history_timelines`,
  `world_history_events`, `world_history_entities`, `world_history_ingest_state`, `world_history_knowledge_rules`,
  `world_history_claim_checks`. `EnsureWorldHistoryRetentionSchema`: `world_history_daily_aggregates`,
  `world_history_seasonal_aggregates`.
- `EnsureWorldTestSchema` and `EnsureWorldTestTelemetrySchema`: `world_test_daily_rollups`,
  `world_test_native_heartbeats`, `world_test_rebellion_memberships`, `world_test_rebellion_movements`,
  `world_test_rebellion_rolls`, `world_test_checkpoint_reports`, `world_test_chunk_counters`,
  `world_test_current_metrics`, `world_test_diagnostic_evidence`, `world_test_manifests`,
  `world_test_relationship_memberships`, `world_test_relationship_pair_memberships`, `world_test_relationship_pairs`,
  `world_test_rollup_queue`.

## Self-tests

`RunWorldHistorySelfTests` (CLI `--run-world-history-tests`), `RunWorldHistoryStressTests`
(`--run-world-history-stress-tests`), `RunWorldTestSelfTests` (`--run-world-test-tests`),
`RunWorldTestRollupSelfTests`, `RunWorldTestTelemetrySelfTests`, `RunCampaignCommandSystemSelfTests`,
`RunCampaignCommandOfflineSimulationChecks`, `RunCampaignCommandLlmMatrixChecks`, `RunArrestSystemSelfTests`,
`RunSocialEventTurnProgressSelfTests`, `RunWildernessVarietySelfTests`, `RunLiveInteractionTestSelfTests`.
VerificationLab suite `campaign_command`. Test and harness files compiled into the server:
`Verification/DialogueMarriageActionTests.cs`, `Verification/GeneratedWildernessVarietySelfTests.cs`, `Verification/SocialEventTurnProgressSelfTests.cs`,
`LiveTesting/LiveInteractionTest.cs`.

## Dependencies

Other modules whose members this module references, most-used first: Platform (261), Dialogue (122),
Persistence (60), Relationships (47), Characters (15), Diplomacy (15), Reputation (14), Portraits (4), Court (2),
Rebellion (1).

Counts are approximate: distinct identifiers defined in exactly one other module and referenced per file, summed.
They show coupling, not a layering rule.
