# Characters module (server)

Character identity and construction: who knows whom (identity and acquaintances), the character editor, character
narratives and the profile library, traits and political beliefs, NPC lives, town notables, encountered residents,
wanderers and the tavern house. The basic character upsert/construct routes are handled in
`Profiles/CharacterConstruction.cs` and `Profiles/CharacterProfiles.cs` in this folder (`CharactersService`).

> Checked against the source on 2026-11-17. [ARCHITECTURE.md](../../../docs/ARCHITECTURE.md) describes the whole server
> and the restructuring direction. Feature docs: [NpcLives](../../../docs/server/NpcLives.md),
> [CharacterConstructionPolicy](../../../docs/server/CharacterConstructionPolicy.md),
> [TraitPercentages](../../../docs/server/TraitPercentages.md).

## Main files

- Identity: `Identity/IdentitySystem.cs`, `Identity/IdentitySynchronizationPerformance.cs`, `Identity/ContextualSelfIntroduction.cs`,
  `Identity/CourtAudienceIdentity.cs`.
- Editor and narratives: `Editor/CharacterEditor.cs`, `CharacterNarrative*.cs`, `Profiles/CharacterProfileLibrary.cs`,
  `Traits/CharacterTraits.cs`, `Traits/TraitPercentages.cs`, `Traits/FoundationTraitRangeVNext.cs`, `Traits/DynamicCharacteristics.cs`,
  `Traits/SkillAwareness.cs`, `Traits/PoliticalBeliefs.cs`, `Traits/PoliticalEvidence.cs`, `Traits/CharacterLifeState.cs`.
- NPC lives and approaches: `NpcLives*.cs`, `NpcLives/NpcApproachConversation.cs`, `NpcLives/NpcLifeInvitationOpening.cs`.
- Populations: `Population/TownNotableProfiles.cs`, `Population/EncounteredResidents.cs`, `Population/EncounteredResidentActions.cs`,
  `Population/WandererPopulation.cs`, `Population/CommonerHousehold.cs`, `Population/CommonerRolePrompt.cs`.
- Tavern house: `Tavern/TavernHouseConversation.cs`, `Tavern/TavernHouseActions.cs`.
- `narrative-editor-ui-contract.mjs`: Control Center UI contract script.

## Service class

Every file is `internal static partial class CharactersService` except `CharactersRoutes.cs`. It
calls `Program` members with an explicit `Program.` qualifier, and `Program` and the other modules call it as
`CharactersService.X`; the members used across that boundary are `internal`. `CharactersRoutes.cs` (the
`CharactersRoutes` class, called from `Platform/RouteTable.cs`) registers the service handlers;
`Profiles/CharacterConstruction.cs` and `Profiles/CharacterProfiles.cs` were `Program` partials split from `Platform/Program.cs`. Dialogue, Relationships, WorldSimulation, Reputation, Court and
Platform call into it for identity, traits, profiles and NPC lives. Its static state (narrative and political-profile
locks, the character editor authority cache, the town profile queue) lives in `CharactersService`. The self-tests
listed below are `CharactersService` members.

## Routes

`/identity/encounter`, `/identity/introduction`, `/identity/query`, `/identity/reset`,
`/identity/debug/know-everyone`, `GET /characters/profile-library/status`, `/characters/profile-library/action`,
`GET /characters/narrative`, `/character-editor/*` (list, load, construct, save, rollback, portrait upload/select,
native poll/report; `GET /character-editor/portrait`), `/government/political-profiles/sync`,
`/notables/profiles/prewarm`, `/npc-lives/*` (dispatched by `NpcLivesApi`), `/tavern-house/respond`,
`/tavern-house/turn-plan`, `/tavern-house/confirm`, `/tavern-house/close`.

CLI commands: `--author-character-narratives`, `--generate-profile-library`, `--validate-profile-library`,
`--migrate-character-profiles`, `--regenerate-character-personalities`, `--audit-foundation-traits-vnext`.

Profile migration and personality regeneration match `--campaign-id` by exact spelling. A targeted campaign with unfinished Save Sync recovery returns its operation ID. An all-campaign run skips that campaign.

## Tables

`EnsureIdentitySchema`: `acquaintances`, `identity_evidence`, `identity_roster`. `EnsureCharacterEditorSchema`:
`character_editor_heads`, `character_editor_native_commands`, `character_editor_reconciliation`,
`character_editor_revisions`. `EnsureNpcLivesSchema`: `character_npc_lives_state`.
`EnsureDynamicCharacteristicsSchema`: `dynamic_characteristics`. Much character state is also kept as campaign JSON
files.

## Self-tests

`RunCharacterEditorSubsystemSelfTests` (CLI `--run-character-editor-tests`), `RunTraitPercentageSelfTests`
(`--run-trait-percentage-tests`), `RunCharacterNarrativeTests`, `RunNarrativePersistenceTests`,
`RunCharacterProfileLibrarySelfTests`, `RunCharacterLifeStateSelfTests`, `RunDynamicCharacteristicsSelfTests`,
`RunFoundationTraitRangeVNextSelfTests`, `RunIdentitySubsystemSelfTests`, `RunSkillAwarenessSelfTests`,
`RunNpcLivesSelfTests`, `RunNpcApproachConversationSelfTests`, `RunNpcLifeInvitationOpeningSelfTests`,
`RunTownNotableProfileSelfTests`, `RunTownNotableNarrativePublicationTests`, `RunEncounteredResidentTests`,
`RunWandererPopulationTests`, `RunStartingChildrenTests`, `RunTavernHouseContractTests`, `RunTavernHouseRosterTests`.

Test files compiled into the server: `Verification/CharacterLifeStateSelfTests.cs`, `Verification/CharacterNarrativePersistenceTests.cs`,
`Verification/CharacterNarrativeProviderTests.cs`, `Verification/CharacterNarrativeSelfTests.cs`, `Verification/ContextualSelfIntroductionSelfTests.cs`,
`Verification/EncounteredResidentsTests.cs`, `Verification/NpcApproachConversationSelfTests.cs`, `Verification/NpcLifeInvitationOpeningSelfTests.cs`,
`Verification/NpcLivesSelfTests.cs`, `Verification/NpcLivesTestFixtures.cs`, `Verification/StartingChildrenTests.cs`, `Verification/TavernHouseContractTests.cs`,
`Verification/TavernHouseRosterTests.cs`, `Verification/TownNotableProfileSelfTests.cs`, `Verification/WandererPopulationTests.cs`.

## Dependencies

Other modules whose members this module references, most-used first: Platform (588), Dialogue (294),
Persistence (74), Relationships (43), Portraits (27), WorldSimulation (17), Court (15), Reputation (13),
Government (2).

Counts are approximate: distinct identifiers defined in exactly one other module and referenced per file, summed.
They show coupling, not a layering rule.
