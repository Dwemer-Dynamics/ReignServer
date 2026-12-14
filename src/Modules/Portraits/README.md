# Portraits module (server)

AI portrait and scene images: portrait generation and refresh, image providers (OpenRouter, Codex), vision checks,
face detection and physique, clothing and outfit changes, shared first-party portraits, portrait derivatives, the
chat view (conversation scene images and wardrobe), encountered-resident portraits, adult portrait rules, tavern
house scenes and native portrait source import. Portrait registration, status, request and diagnosis routes are
in `Portraits/Generation/PortraitRequests.cs` (`PortraitsService`).

> Checked against the source on 2026-11-17. [ARCHITECTURE.md](../../../docs/ARCHITECTURE.md) describes the whole server
> and the restructuring direction. Feature docs:
> [PORTRAIT_PRODUCT_PIPELINE](../../../docs/server/PORTRAIT_PRODUCT_PIPELINE.md),
> [PetitionerPortraitPromptLibrary](../../../docs/server/PetitionerPortraitPromptLibrary.md).

## Main files

- Generation: `Generation/PortraitGeneration.cs`, `Generation/PortraitRefresh.cs`, `Drivers/PortraitProviderFailure.cs`,
  `Drivers/OpenRouterImageProvider.cs`, `Drivers/CodexImageProvider.cs`, `Generation/ImageProfileControlCenter.cs`, `Generation/AdultPortraitGeneration.cs`,
  `Sources/EncounteredResidentPortraits.cs`, `Sources/NativePortraitSourceGeneration.cs`.
- Image analysis and codecs: `Appearance/PortraitVision.cs`, `Appearance/PortraitFaceDetection.cs` (loads the
  `version-RFB-320.onnx` face model from `portrait_models/` beside the executable; the source copy is in
  `resources/portrait-models`), `Appearance/PortraitPhysique.cs`, `Appearance/PortraitPhysicalConfidenceCatalog.cs`,
  `Drivers/LinuxImageCodec.cs`.
- Clothing: `Wardrobe/PortraitClothingCatalog.cs`, `Wardrobe/OutfitChanges.cs`.
- Shared portraits and derivatives: `Sources/SharedPortraitGeneration.cs`, `Sources/SharedPortraitRebuild.cs`,
  `Generation/PortraitDerivativeJobs.cs`.
- Chat view: `ChatView/ChatView.cs`, `ChatView/ChatViewAppearance.cs`, `ChatView/ChatViewImageCapabilities.cs`, `ChatViewWardrobe*.cs`.
- Tavern: `Sources/TavernHouseSceneGeneration.cs`, `Sources/PreparedTavernPortraitSources.cs` (the
  `--import-tavern-native-sources` command, handled before normal startup).
- `portrait-profile-ui-contract.mjs`: Control Center UI contract script.

## Service class

Every file except `PortraitsRoutes.cs` and `Drivers/LinuxImageCodec.cs` (its own `LinuxImageCodec` class) holds
`internal static partial class PortraitsService` (not a `Program` partial). It calls `Program` members with an
explicit `Program.` qualifier, and `Program` and the other modules call it as `PortraitsService.X`; the members used
across that boundary are `internal`. `PortraitsRoutes.cs` (an `internal static` route class called from `Platform/RouteTable.cs`) registers the service
handlers; the portrait registration, status, request and diagnosis handlers are in `Generation/PortraitRequests.cs` (also
`PortraitsService`, formerly a `Program` partial). The module's static state (generation and derivative job state, the chat view and Codex image gates,
outfit change operations, the face-detection session and the vision model catalog) lives in `PortraitsService`.

## Routes

`/portraits/generate`, `/portraits/generate/status`, `GET /portraits/vision/models`, `/portraits/outfit/*`
(dispatched by `OutfitChangeApi`), `GET /portraits/shared-generation/catalog|status`,
`/portraits/shared-generation/open-folder|generate-one|delete-one|build-missing|cancel`,
`/portraits/derivatives/build-missing|rebuild-fallback`, `GET /portraits/derivatives/status`, `/chat-view/*`
(dispatched by `ChatViewApi`), `/tavern-house/scene`.

## Tables

`EnsureChatViewWardrobeSchema`: `chat_view_wardrobe_evidence`. The chat view's `chat_view_frames`, `chat_view_jobs`
and `chat_view_requests` are created in Dialogue (`ChatViewSources.cs`). Generated images live in campaign and
`PortraitCache` folders, not in PostgreSQL.

## Self-tests

`RunPortraitDerivativeSelfTests` (CLI `--run-portrait-derivative-tests`), `RunSharedPortraitGenerationSelfTests`
(`--run-shared-portrait-generation-tests`), `RunPortraitProviderAdapterContractTests`
(`--run-portrait-provider-adapter-tests`), `RunPortraitRefreshContractTests`, `RunPortraitVisionContractTests`,
`RunPortraitPhysiqueContractTests`, `RunOutfitChangeContractTests`, `RunAdultPortraitContractTests`,
`RunCodexImageProviderContractTests`, `RunOpenRouterImageProviderContractTests`, `RunPreparedTavernPortraitSourceTests`,
`RunChatViewContractTests` and the chat view checks, all `PortraitsService` members.

Test files compiled into the server: `Verification/AdultPortraitContractTests.cs`, `Verification/BackgroundPortraitContracts.cs`,
`Verification/ChatViewSelfTests.cs`, `Verification/ChatViewWardrobeCoverageSelfTests.cs`, `Verification/ChatViewWardrobeSelfTests.cs`,
`Verification/CodexImageProviderContractTests.cs`, `Verification/OpenRouterImageProviderContractTests.cs`, `Verification/OutfitChangeContractTests.cs`,
`Verification/PortraitPhysiqueContractTests.cs`, `Verification/PortraitRefreshContractTests.cs`, `Verification/PortraitVisionContractTests.cs`,
`Verification/PreparedTavernPortraitSourceTests.cs`.

## Dependencies

Other modules whose members this module references, most-used first: Platform (328), Dialogue (120),
Persistence (28), Characters (15), Relationships (4), Court (2).

Counts are approximate: distinct identifiers defined in exactly one other module and referenced per file, summed.
They show coupling, not a layering rule.
