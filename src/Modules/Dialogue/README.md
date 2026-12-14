# Dialogue module (server)

## Conversation budget and memory selection

The general writer allocation goal is 64,000 estimated **input** tokens. Compact turns prefer
14,000 for everyday talk, 18,000 for companions, 24,000 for recall or negotiation and 32,000
for full context. Protected evidence, recent history and explicit overrides can change the allocation.
These are targets. The configured reply allowance remains separate.
An explicit operator input limit is binding, even when set above the goal. For verified shared contexts,
subtract the actual output allowance, a 2,048-token safety reserve and any runtime reserve from the
verified context and honor the lower applicable limit. A verified output maximum is enforced independently.
Unknown provider capacity stays unknown. A zero input allowance with `hasHardInputLimit=false` means
no known hard limit. Diagnostics distinguish the allocation target, actual limits and combined estimate.

If protected evidence plus late framing would overflow, dialogue and event writers use shorter versions
of the two stock tone guides, preserving the calendar, station, character voice and boundaries. Only
recognized content hashes qualify. Custom tone and office rules, personal history, action definitions,
schemas, public witness classification and all evidence remain intact. The writer also groups identical
observed roster statuses after audience filtering, shortens private gossip classification guidance and
omits instructions for *updating* an existing question only when the verified ledger is empty. New-question
rules remain. This happens before evidence hashing. Optional records can be omitted whole.
After dialogue and event messages are assembled, a local adapter preview guides removal of the
lowest-ranked whole optional memories whose evidence hashes match. Ambiguous records stay intact.
The final dispatch check independently measures the actual serialized request with provider metadata
and tools. Estimates can differ from provider token counts. Going over the goal alone permits dispatch
without shortening the reply or retrying. Missing protected evidence or an exceeded hard limit stops it.

The recent window is a candidate set. Keep recent original speech, identity, relationship milestones,
obligations and the current exchange. Rank older complete exchanges against the current question and search
for later qualifications. Use bounded summaries and relevant public news as secondary evidence. Recall
can establish the speaker's report of a story event. Native actions, recipient knowledge and delivery
require separate evidence. Banter retains its smaller shared-audience budget. Shared group state never
authorizes a participant to read another participant's private history.

### References in current dialogue

Precision writers retain the lexical `queryNeeds` signal. Only a narrow present-tense gesture inside
balanced action markers can clear a referent warning. The current scene must establish a single
compatible interlocutor or a visible group, and the delivered role map and player contribution must
agree. A name elsewhere in the input cannot settle a pronoun. Uncertain references retain a short
instruction in the structured message rules. Independent chronology and commitment checks continue.
This decision establishes no fact, identity, consent, private knowledge or mechanical outcome.

Check `referentDisposition` and `unresolvedNeeds` after assembly. In Party Chat, group diagnostics by
`referentContributionKey` when present, keeping each observer's decision separate. The key groups one
contribution across speakers and contains no player text. Precomputed or standalone memory packets
without a structured writer retain conservative uncertainty. No extra helper or provider call is needed.

The isolated memory precision suite exercises production retrieval, envelope assembly and wire preflight.
Compare the historySelection diagnostic with the final provider preflight. The former measures memory
alone and the latter covers the full request. Neither is a billing record.

The conversation pipeline and memory: conversation sessions and continuity, prompt composition and caching,
structured actions in dialogue, grounding and claim validation, categorized, semantic and specialist memory, group
and party conversation, drinking and intoxication, personal gossip, communications, temporary guests, and the final
conversation gauntlet qualification system. The main turn handlers (`/dialogue/respond`, `/party-chat/respond`,
`/memory/build_context`, `/context/*`) are `DialogueService` files: `Conversation/Turns/DialogueTurns.cs`,
`Conversation/Turns/EventConversations.cs`, `Memory/Retrieval/MemoryStore.cs`, `Memory/Retrieval/MemoryPacket.cs`, `Memory/Retrieval/MemoryRetrieval.cs`,
`Memory/Retrieval/ContextPulls.cs` and `Prompts/Composition/PromptContext.cs` (formerly `Program.<Area>.cs` partials).

> Checked against the source on 2026-11-17. [ARCHITECTURE.md](../../../docs/ARCHITECTURE.md) describes the whole server
> and the restructuring direction. Feature docs in [docs/server](../../../docs/server/README.md), for example
> StructuredActions, ConversationGrounding, DialogueClaimValidation, MemoryPrecision, SpecialistMemory,
> FinalConversationGauntlet.

## Ownership of a dialogue turn

DialogueRoutes registers handlers. DialogueService coordinates the turn and owns the dispatch gate,
queues, capacity catalog and prompt caches. Other modules enter through that service.

| Responsibility | Owner | Boundary |
|---|---|---|
| Scope and template selection | [ConversationPromptPolicy](Prompts/Composition/ConversationPromptPolicy.cs) | Chooses writing rules while preserving custom templates. |
| Recall queries | [ConversationRecallStore](Data/ConversationRecallStore.cs) | Loads active exchanges and bounded windows on the caller’s connection. Rows are unfiltered. |
| Memory selection | [CompactConversationMemory](Memory/Selection/CompactConversationMemory.cs) | Checks visibility on linked turns and ranks eligible evidence for one observer. Never reuse a batch across observers or saves. |
| Reply validation | [ConversationReply](Conversation/Delivery/ConversationReply.cs) | Decodes one authored answer. Only the final delivery path may authorize an insertion or action. |
| Schema and migrations | [DialogueSchema](Data/DialogueSchema.cs) and [categorized memory migrations](Memory/Summaries/CategorizedMemory.Migrations.cs) | Keep schema changes in Data and ordered migration steps under Memory. |

Verification folders contain checks excluded from the runtime-only build. Keep split partial implementations next to their primary file.
Provider transport and usage parsing belong to Platform. A streaming activity signal contains no dialogue.

## Folders

The module's files are grouped into feature folders (namespaces are unchanged; `DialogueRoutes.cs` and
the `Data/` stores sit beside them):

- `Conversation/`: conversation state and continuity, `Conversation*.cs`, `Conversation/Turns/LogicalConversation.cs`,
  `Conversation/Delivery/SinglePassConversation.cs`, `Conversation/Continuity/RoleplayContinuity.cs`, `GroupConversation*.cs`, `Conversation/Turns/TemporaryGuestDialogue.cs`,
  `MotiveAwareConversation*.cs`, `Conversation/Continuity/CharacterCommitments.cs`, `Conversation/Perception/PlayerInputAudience.cs`, `Conversation/Perception/PlayerPerformanceContext.cs`,
  `Conversation/Agency/PoliticalDangerPosture.cs`.
- `Drinking/`: `Drinking/ConversationBeverages.cs`, `ConversationDrink*.cs`, `ConversationIntoxication*.cs`.
- `Prompts/`: `Prompt*.cs`, `Prompts/Composition/ProviderResponseRecovery.cs`, `Prompts/Composition/RetiredPromptMigration.cs`, `Codex*.cs`, `Prompts/Composition/CultureVoice.cs`.
- `Actions/`: `Actions/StructuredActions.cs`, `Actions/PlayerActionIntents.cs`, `DialogueAction*.cs`, `Actions/DialogueAgencyEvidence.cs`,
  `Actions/ConversationEffectAcceptance.cs`, `Actions/AcceptedItemGiftRouting.cs`.
- `Grounding/`: `DialogueClaim*.cs`, `Grounding/DialogueAccuracy.cs`, `Grounding/DialogueAnswerSupport.cs`, `Grounding/DialogueIntegrity.cs`,
  `Grounding/DialogueQuestionCoverage.cs`, `ConversationGrounding*.cs`, `Grounding/ConversationInputGrounding.cs`, `Grounding/ConversationEvidence.cs`.
- `Memory/`: `CategorizedMemory*.cs`, `SemanticMemory*.cs` (also starts and supervises the vector worker),
  `Memory*.cs`, `Memory/Retrieval/LateInteractionMemory.cs`, `Memory/Knowledge/TemporalKnowledgeGraph.cs`, `Memory/Knowledge/SharedActivityMemory.cs`,
  `Memory/Knowledge/WorldHistoryDialogueMemory.cs`, `Memory/Retrieval/ConversationRouteMemory.cs`, `Memory/Knowledge/LieDetection.cs`.
- `Gossip/`: `PersonalGossip*.cs`.
- `Communications/`: `Communication*.cs`, `Communications/CorrespondenceMemory.cs`, `Communications/PartyBanter.cs`, `Communications/ChatViewSources.cs`.
- `Qualification/`: `Qualification/NpcDialogueAudit.cs`, `Qualification/PartyDialogueAudit.cs`, `ConversationReadiness*.cs`,
  `Qualification/ConversationQualificationFixtures.cs`, `Qualification/InteractionReplayCorpus.cs`, the `*Replay*.cs` files and
  `Qualification/SovereignDemeanorQualification.cs`.
- `FinalGauntlet/`: `FinalConversationGauntlet*.cs` (the final conversation gauntlet controller, catalog and evaluation).

Self-test files sit beside the code they test, and split partial files (`Name.*.cs`) stay in the same folder as `Name.cs`.

## Noble whereabouts

In individual, Party Chat and social-event dialogue, ask a noble “Where was Lady Lena last seen?”
or “Do you know where Lena of Clan Hawk went?” A short follow-up such as “When was that?”
uses the last accepted subject in that conversation for that speaker, with a second check against
the transcript they can hear. Namesakes require clarification. The model receives one lead in
the protected live turn, for example “Word reached me that Lena rode into Marunath about two
days ago. I’d ask at the gates, though she may have moved on.” A missing report gives no basis
for guessing. Someone plainly in the room takes precedence.

Only actual town and castle arrivals of available adult lords count. The campaign behavior keeps
the three latest distinct arrivals per noble in an optional native string list. Old saves start
empty. The nearest settlement, a party’s orders, a fief and the player's encyclopedia are never
used as evidence. Capture, death and changes of allegiance invalidate earlier leads. Both nobles
must still belong to the same real kingdom. A prisoner or hostile audience cannot obtain a lead.

* Clanmates have an 85% chance per arrival after six campaign hours. Other nobles in the kingdom
  have a 55% chance after twelve hours, allowing news to travel more slowly outside the household.
* A stable hash of campaign, listener, traveler, settlement and entry minute decides receipt.
  A missed or pending report leaves an older heard one usable. A newer heard report replaces it.
* The speaker gives an approximate age, cautions that news is old from day three, and stops
  offering it at seven days. No additional model request, background polling or server migration
  is needed. Save/load preserves the reports. Conversation focus is session-only.

## Routes

`/memory/conversation/start|finish|recover`, `/memory/conversation_finished`, `GET /memory/background/status`,
`GET /memory/embeddings/status`, `/memory/embeddings/reindex`, `/memory/embeddings/retry-failed`,
`GET /llm/prompt-cache/status`, `/llm/prompt-cache/probe`, `GET /audit/prompt`, `/world-history/lie-check`,
`GET /world-history/lie-checks`, `/conversation-scene/hourly-tick`, `/conversation-scene/formal-outfits/scan`,
`/party-chat/turn-plan`, `/party-banter/*`, `/communications/*` (and `GET /communications/status`), `/gossip/test`,
`/gossip/tick`, `GET /gossip/status`.

Test and qualification routes: `/tests/npc-dialogue/*`, `/tests/party-dialogue/*`, `/tests/final-gauntlet/*`
(catalog, state fingerprint, run start/promote/resume/pause/cancel/status/report, case lease/result, action
evidence, fault arm, review pack), `/tests/live/readiness*`, `/tests/live/fixtures/*`, `/tests/replay-corpus*`.

CLI: `--run-motive-conversation-tests`, `--run-sovereign-demeanor-provider-tests`,
`--reclassify-sovereign-demeanor-report`, `--run-prompt-caching-tests`, `--run-conversation-scene-state-tests`,
`--continuity-repair` (see also `scripts/Repair-ConversationContinuity.ps1`).

## Tables

Created lazily by about 28 `Ensure*Schema` methods (for example `EnsureCategorizedMemorySchema`,
`EnsureSemanticMemorySchema`, `EnsureConversationContinuitySchema`, `EnsurePersonalGossipSchema`,
`EnsureTemporalKnowledgeGraphSchema`). `EnsureCategorizedMemorySchema` and `EnsureSemanticMemorySchema` run for
every campaign on its first connection.

- Conversations: `conversation_sessions`, `conversation_turns`, `conversation_accepted_units`,
  `conversation_action_outbox`, `conversation_continuity`, `conversation_continuity_pending`,
  `conversation_continuity_repairs`, `conversation_continuity_versions`, `conversation_input_receipts`,
  `conversation_reference_edges`, `conversation_route_acceptance`, `conversation_scene_state`,
  `conversation_scene_handoffs`, `conversation_scene_proposals`, `conversation_motive_cooldowns`,
  `conversation_negotiations`, `conversation_negotiation_turns`, `conversation_banter_episodes`,
  `conversation_drink_scene`, `conversation_drinking_turns`, `conversation_intoxication`,
  `group_conversation_state`, `group_conversation_contributions`, `character_performance_events`,
  `knowledge_receipts`.
- Memory: `memory_sources`, `memory_projections`, `memory_background_jobs`, `memory_continuity_branches`,
  `memory_precision_state`, `memory_specialist_sources`, `memory_late_interaction_sources`,
  `memory_late_interaction_attempts`, `memory_restored_sources`, `memory_restored_source_context`,
  `memory_restored_letters`, `memory_restored_letter_context`, `embedding_documents`, `embedding_jobs`,
  `temporal_knowledge_nodes`, `temporal_knowledge_edges`, `temporal_knowledge_assertions`,
  `shared_activity_events`, `shared_activity_observers`, `shared_activity_deliveries`, `shared_travel_contact`,
  `world_history_claim_beliefs`, `world_history_lie_checks`.
- Social: `personal_gossip_clock`, `personal_gossip_history`, `personal_gossip_messages`, `personal_gossip_topics`,
  `personal_gossip_test_fixtures`, `communication_history`, `communication_messages`, `chat_view_frames`,
  `chat_view_jobs`, `chat_view_requests`.
- `reign_meta.final_gauntlet_*` controller tables (`FinalGauntletStore`, metadata connection, outside campaign
  schemas).
- Self-test only: `sentinel`, `source_probe`, `route_atomic_fixture`, `gauntlet_rollback_probe`.

## Self-tests

About 87 suites, for example `RunStructuredActionSelfTests`, `RunCategorizedMemorySubsystemSelfTests`,
`RunSemanticMemorySelfTests`, `RunMemoryPrecisionSelfTests`, `RunPromptCachingSelfTests`,
`RunConversationContinuitySelfTests`, `RunPersonalGossipSelfTests`, `RunCommunicationSelfTests`,
`RunCodexConversationSelfTests` and the `RunFinalConversationGauntlet*SelfTests` family. Most are reached from
`Platform/Verification/VerificationLab.cs` (suites `pipeline`, `memory_precision`, `contracts`) or from aggregate suites inside
this module (for example `Prompts/Composition/PromptCaching.cs`).

Test, fixture and replay files compiled into the server: every `*SelfTests.cs` and `*Tests.cs` file here (66 files),
plus `Qualification/ConversationQualificationFixtures.cs`, `FinalGauntlet/FinalConversationGauntletFixtures.cs`, `Qualification/DenseMemoryReplay.cs`,
`Qualification/DialogueAttributionReplay.cs`, `Qualification/MemoryAccuracyReplay.cs`, `MemoryEvidenceReplay*.cs`, `Qualification/NpcDialogueAudit.cs`,
`Qualification/PartyDialogueAudit.cs`, `Qualification/InteractionReplayCorpus.cs` and the final gauntlet controller files.

## Dependencies

Other modules whose members this module references, most-used first: Platform (2318), Persistence (303),
Characters (118), WorldSimulation (93), Relationships (91), Court (55), Portraits (46), Reputation (12),
Rebellion (3), Diplomacy (1).

Counts are approximate: distinct identifiers defined in exactly one other module and referenced per file, summed.
They show coupling, not a layering rule.
