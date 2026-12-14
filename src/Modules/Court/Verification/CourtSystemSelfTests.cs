using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ReignServer
{
    internal static partial class CourtService
    {
#if !REIGN_EXCLUDE_VERIFICATION
        private static void VerifyOwnedCourtSupply(string campaign, string timeline,
            Action<string, bool, string, object> add)
        {
            const string session = "owned_supply_session", host = "town_owned_supply", command = "owned_supply_command";
            const string previous = "fixture_old_restore", current = "fixture_current_restore";
            var adopted = WorldSimulationService.WorldHistoryOpenTimelineApi(TestDict("campaignId", campaign, "timelineId", timeline));
            var opened = CourtSessionOpenApi(TestDict("campaignId", campaign, "timelineId", timeline, "commandId", "open_owned_supply",
                "sessionId", session, "expectedRevision", 0, "authority", "royal", "playerIsKingdomRuler", true,
                "scope", "capital", "hostSettlementStringId", host, "capitalSettlementStringId", host));
            if (!ReadBool(adopted, "ok", false) || !ReadBool(opened, "ok", false))
                throw new InvalidOperationException("The isolated Court supply owner fixture could not open its capital and timeline.");

            var transfer = TestDict("sourceSettlementStringId", "source", "targetSettlementStringId", "target",
                "itemStringId", "grain", "amount", 25, "goldAmount", 0, "vassalConsentGranted", true);
            var request = TestDict("campaignId", campaign, "timelineId", timeline, "sessionId", session,
                "hostSettlementStringId", host, "expectedRevision", ReadLong(opened, "revision", -1), "commandId", command,
                "sharedActivityGeneration", previous, "transfer", transfer, "termsHash", CourtHash(CourtCanonicalJson(transfer)));
            using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
            {
                DialogueService.EnsureMemoryPrecisionSchema(connection);
                // Native Save Sync publishes restoration ownership in this same singleton.
                DialogueStore.UpdateMemoryPrecisionState2(connection, TestDict("generation", previous, "ts", 1L));
                DialogueStore.UpdateMemoryPrecisionState2(connection, TestDict("generation", current, "ts", 2L));
            }

            (int Commands, int Audits) Counts(string commandId)
            {
                using var connection = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaign);
                var key = TestDict("campaign", campaign, "timeline", timeline, "command", commandId);
                int commands = CourtStore.SelectCourtCommands(connection, key).Count;
                var audit = ReignDatabase.QuerySql(connection, @"SELECT COUNT(*) AS count FROM court_audit
WHERE campaign_id=$campaign AND timeline_id=$timeline AND command_id=$command;", key).Single();
                return (commands, ReadInt(audit, "count", -1));
            }

            var stale = CourtSupplyValidateOwnedApi(request);
            add("owned_supply_stale_restore_rejects_before_replay_or_writes",
                !ReadBool(stale, "ok", true) && !stale.ContainsKey("nativeActions") && Counts(command) == (0, 0),
                "A request prepared before the stored restore owner changed leaves no command, audit or native plan.", stale);

            request["sharedActivityGeneration"] = current;
            var accepted = CourtSupplyValidateOwnedApi(request);
            var replay = CourtSupplyValidateOwnedApi(request);
            request["sharedActivityGeneration"] = previous;
            var staleReplay = CourtSupplyValidateOwnedApi(request);
            var actions = ReadDictionaryList(accepted, "nativeActions");
            add("owned_supply_current_restore_accepts_once",
                ReadBool(accepted, "ok", false) && ReadString(accepted, "sharedActivityGeneration", "") == current
                && ReadString(accepted, "sessionId", "") == session && actions.Count == 1
                && ReadString(actions[0], "type", "") == "transfer_item" && ReadInt(actions[0], "amount", 0) == 25
                && ReadBool(replay, "idempotentReplay", false) && ReadBool(replay, "ok", false)
                && !ReadBool(staleReplay, "ok", true) && !staleReplay.ContainsKey("nativeActions") && Counts(command) == (1, 1),
                "Only exact current ownership can accept or replay one stored supply command and one audit.", accepted);

            Dictionary<string, object> PaidRequest(string id, string payer, object version, string viewer = "fixture_player")
            {
                var paidTerms = new Dictionary<string, object>(transfer, StringComparer.Ordinal);
                paidTerms["goldAmount"] = 10;
                paidTerms["goldPayerKind"] = "hero";
                paidTerms["goldPayerStringId"] = payer;
                paidTerms["goldRecipientKind"] = "settlement";
                paidTerms["goldRecipientStringId"] = "source";
                if (version != null) paidTerms["paidSupplyRecoveryVersion"] = version;
                var paidRequest = new Dictionary<string, object>(request, StringComparer.Ordinal);
                paidRequest["sharedActivityGeneration"] = current;
                paidRequest["playerHeroStringId"] = viewer;
                paidRequest["commandId"] = id;
                paidRequest["transfer"] = paidTerms;
                paidRequest["termsHash"] = CourtHash(CourtCanonicalJson(paidTerms));
                return paidRequest;
            }

            string paidCommand = command + "_paid";
            var paidRequest = PaidRequest(paidCommand, "fixture_player", 1);
            bool TermsOnly(Dictionary<string, object> result, Dictionary<string, object> submitted)
                => ReadBool(result, "ok", false) && ReadString(result, "result", "") == "court_paid_supply_terms_checked"
                    && ReadBool(result, "nativeAuthorizationRequired", false)
                    && ReadDictionaryList(result, "nativeActions").Count == 0 && !result.ContainsKey("receipt")
                    && !result.ContainsKey("idempotentReplay")
                    && ReadString(result, "termsHash", "") == ReadString(submitted, "termsHash", "")
                    && CourtCanonicalJson(ReadDictionary(result, "checkedTransfer")) == CourtCanonicalJson(ReadDictionary(submitted, "transfer"));

            var paid = CourtSupplyValidateOwnedApi(paidRequest);
            var paidRepeat = CourtSupplyValidateOwnedApi(paidRequest);
            add("owned_paid_supply_checks_terms_without_native_authorization_or_writes",
                TermsOnly(paid, paidRequest) && TermsOnly(paidRepeat, paidRequest) && Counts(paidCommand) == (0, 0),
                "A current owned request checks terms without recording a paid command or emitting a native action.", paid);

            var changedClaims = PaidRequest(paidCommand, "different_claimed_hero", 1, "different_claimed_hero");
            var changedTerms = CourtSupplyValidateOwnedApi(changedClaims);
            add("owned_paid_supply_caller_aliases_remain_terms_only",
                TermsOnly(changedTerms, changedClaims) && ReadString(changedTerms, "termsHash", "") != ReadString(paid, "termsHash", "")
                && Counts(paidCommand) == (0, 0),
                "Changing both caller-supplied wallet names cannot authenticate that wallet or persist a paid authorization.", changedTerms);

            var missingVersion = CourtSupplyValidateOwnedApi(PaidRequest(paidCommand + "_missing", "fixture_player", null));
            var numericString = CourtSupplyValidateOwnedApi(PaidRequest(paidCommand + "_string", "fixture_player", "1"));
            var otherPayer = CourtSupplyValidateOwnedApi(PaidRequest(paidCommand + "_other", "other_hero", 1));
            add("owned_paid_supply_rejects_invalid_version_or_other_wallet_without_writes",
                new[] { missingVersion, numericString, otherPayer }.All(r => !ReadBool(r, "ok", true) && !r.ContainsKey("nativeActions"))
                && Counts(paidCommand + "_missing") == (0, 0) && Counts(paidCommand + "_string") == (0, 0)
                && Counts(paidCommand + "_other") == (0, 0),
                "Paid validation requires version one and its named player wallet.", otherPayer);

            var legacyPaidRequest = PaidRequest(paidCommand + "_legacy", "fixture_player", 1);
            var legacyPaid = CourtSupplyValidateApi(legacyPaidRequest);
            var genericTerms = ReadDictionary(legacyPaidRequest, "transfer");
            genericTerms["type"] = "transfer_item";
            var genericPaid = ValidateCourtNativeActions(TestDict("nativeActions", new ArrayList { genericTerms }), out string genericError);
            add("paid_supply_legacy_and_generic_admission_cannot_emit_native_action",
                !ReadBool(legacyPaid, "ok", true) && !legacyPaid.ContainsKey("nativeActions") && genericPaid.Count == 0
                && !string.IsNullOrWhiteSpace(genericError) && Counts(paidCommand + "_legacy") == (0, 0),
                "Legacy and generic requests cannot authorize paid native roster or wallet effects.", legacyPaid);

            string legacyZeroId = command + "_legacy_text_zero";
            var legacyZeroTerms = new Dictionary<string, object>(transfer, StringComparer.Ordinal) { ["goldAmount"] = "0" };
            var legacyZero = CourtSupplyValidateApi(TestDict("campaignId", campaign, "timelineId", timeline,
                "commandId", legacyZeroId, "transfer", legacyZeroTerms, "termsHash", CourtHash(CourtCanonicalJson(legacyZeroTerms))));
            var legacyZeroActions = ReadDictionaryList(legacyZero, "nativeActions");
            add("legacy_text_zero_supply_keeps_the_unpaid_contract",
                ReadBool(legacyZero, "ok", false) && legacyZeroActions.Count == 1
                && ReadString(legacyZeroActions[0], "goldAmount", "") == "0" && Counts(legacyZeroId) == (1, 1),
                "Existing explicit text-zero terms remain an unpaid supply validation.", legacyZero);

            request["sharedActivityGeneration"] = current;
            long priorRevision = ReadLong(opened, "revision", -1);

            Dictionary<string, object> TickSitting(string state, long revision) => CourtSessionTickApi(
                TestDict("campaignId", campaign, "timelineId", timeline, "sessionId", session,
                    "expectedRevision", revision, "commandId", "owned_supply_tick_" + state, "state", state));

            var refreshed = TickSitting("sitting", priorRevision);
            long currentRevision = ReadLong(refreshed, "revision", -1);
            var staleSitting = CourtSupplyValidateOwnedApi(request);
            add("owned_supply_stale_sitting_rejects_before_replay",
                ReadBool(refreshed, "ok", false) && currentRevision == priorRevision + 1
                && !ReadBool(staleSitting, "ok", true) && !staleSitting.ContainsKey("nativeActions")
                && Counts(command) == (1, 1),
                "Updating the sitting revision stops replay of the earlier supply command without new writes.", staleSitting);

            foreach (string state in new[] { "Closed", "Inactive", "Interrupted" })
            {
                var tick = TickSitting(state, currentRevision);
                long inactiveRevision = ReadLong(tick, "revision", -1);
                string refusedCommand = command + "_" + state;
                request["commandId"] = refusedCommand;
                request["expectedRevision"] = inactiveRevision;
                var refused = CourtSupplyValidateOwnedApi(request);
                add("owned_supply_" + state.ToLowerInvariant() + "_spelling_rejects_before_writes",
                    ReadBool(tick, "ok", false) && inactiveRevision == currentRevision + 1
                    && !ReadBool(refused, "ok", true) && !refused.ContainsKey("nativeActions")
                    && ReadString(refused, "error", "") == "The exact capital Court sitting is no longer current."
                    && Counts(refusedCommand) == (0, 0),
                    "The legacy tick accepts this state spelling, but the owned supply route cannot authorize it.", refused);
                currentRevision = inactiveRevision;
            }
        }

        internal static List<Dictionary<string, object>> RunCourtSelfTests()
        {
            List<Dictionary<string,object>> results=new List<Dictionary<string,object>>();Action<string,bool,string,object> add=(id,passed,summary,data)=>results.Add(new Dictionary<string,object>{{"ok",true},{"passed",passed},{"suite","court_system"},{"caseId",id},{"name",id},{"summary",summary},{"data",data??new Dictionary<string,object>()},{"durationMs",0}});
            string campaign="__court_self_test_"+Guid.NewGuid().ToString("N"),timeline="timeline_a",session="session_test";string path=CampaignFileService.CampaignDirectory(campaign);
            try
            {
                Dictionary<string,object> denied=CourtSessionOpenApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","denied"},{"expectedRevision",0},{"sessionId","clan_session"},{"authority","clan"},{"playerIsKingdomRuler",false},{"hostSettlementStringId","town_test"},{"worldDay",10d},{"playerHeroStringId","player"}});add("non_royal_session_rejected",!ReadBool(denied,"ok",true),"Clan leadership and settlement ownership cannot open Court.",denied);
                Dictionary<string,object> open=CourtSessionOpenApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","open"},{"expectedRevision",0},{"sessionId",session},{"authority","royal"},{"playerIsKingdomRuler",true},{"hostSettlementStringId","town_test"},{"capitalSettlementStringId","town_test"},{"scope","capital"},{"worldDay",10d},{"playerHeroStringId","player"}});add("session_open",ReadBool(open,"ok",false)&&ReadLong(open,"revision",0)==1&&ReadString(open,"scope","")=="capital","A current kingdom ruler opens a capital-scoped royal session with revision and receipt.",open);
                Dictionary<string,object> option=new Dictionary<string,object>{{"optionId","accept"},{"label","Accept"},{"consequences",new Dictionary<string,object>()}};
                List<object> candidates=new List<object>();
                for(int i=0;i<8;i++) candidates.Add(new Dictionary<string,object>
                {
                    {"sourceKey","source_"+i},{"kind","petition"},{"title","Matter "+i},{"createdDay",10d},{"dueDay",i<2?10d+i:-1d},
                    {"priority",100-i},{"isMajorRealmEvent",i<2},{"isAmbientRoleplay",i>5},{"options",new List<object>{option}}
                });
                candidates.Add(new Dictionary<string,object>{{"sourceKey","source_0"},{"kind","petition"},{"title","Duplicate"},{"options",new List<object>{option}}});
                Dictionary<string,object> agenda=CourtAgendaBuildApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","agenda"},{"expectedRevision",1},{"sessionId",session},{"agendaDay",10},{"worldDay",10d},{"candidateMatters",candidates},{"playerHeroStringId","player"}});List<Dictionary<string,object>> agendaRows=ReadDictionaryList(agenda,"agenda");add("agenda_limit_dedup_caps",ReadBool(agenda,"ok",false)&&agendaRows.Count<=6&&agendaRows.Count(x=>ReadBool(x,"is_major",false))<=1,"Agenda caps six matters, deduplicates sources, and caps major events.",agenda);
                Dictionary<string,object> replay=CourtAgendaBuildApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","agenda"},{"expectedRevision",1},{"sessionId",session}});add("command_idempotency",ReadBool(replay,"idempotentReplay",false),"Duplicate command returns the stored receipt without a second mutation.",replay);
                bool terminalReplayStable=false,crossTimelineStable=false;using(ReignDbConnection c=ReignDatabase.OpenCampaignConnection(campaign)){EnsureCourtSchema(c);CourtApiContext terminalContext=new CourtApiContext{CampaignId=campaign,TimelineId=timeline,SessionId=session,WorldDay=10d};Dictionary<string,object> terminalCandidate=new Dictionary<string,object>{{"matterId","court_terminal_replay"},{"sourceKey","terminal_replay"},{"kind","petition"},{"title","Terminal replay"},{"options",new List<object>{option}}};UpsertCourtMatterCandidate(c,terminalContext,session,terminalCandidate);CourtStore.UpdateCourtMatters7(c, new Dictionary<string,object>{{"id","court_terminal_replay"},{"campaign",campaign},{"timeline",timeline}});UpsertCourtMatterCandidate(c,terminalContext,session,terminalCandidate);Dictionary<string,object> terminalRow=CourtStore.CountCourtMatters(c, new Dictionary<string,object>{{"id","court_terminal_replay"},{"campaign",campaign},{"timeline",timeline}}).FirstOrDefault();terminalReplayStable=ReadInt(terminalRow,"count",0)==1&&ReadString(terminalRow,"state","")=="resolved";CourtApiContext branchContext=new CourtApiContext{CampaignId=campaign,TimelineId="timeline_b",SessionId="session_branch",WorldDay=10d};UpsertCourtMatterCandidate(c,branchContext,"session_branch",terminalCandidate);UpsertCourtMatterCandidate(c,branchContext,"session_branch",terminalCandidate);Dictionary<string,object> branchRows=CourtStore.CountCourtMatters2(c, new Dictionary<string,object>{{"campaign",campaign}}).FirstOrDefault();crossTimelineStable=ReadInt(branchRows,"count",0)==2&&ReadInt(branchRows,"ids",0)==2&&ReadInt(branchRows,"timelines",0)==2;}add("terminal_matter_replay_idempotency",terminalReplayStable,"A restored native candidate cannot duplicate or resurrect an already-terminal matter in the same campaign timeline.",new Dictionary<string,object>{{"stable",terminalReplayStable}});add("cross_timeline_matter_id_namespace",crossTimelineStable,"A stable candidate id is deterministically namespaced when the same campaign replays it on another timeline, preserving both branches without a primary-key collision.",new Dictionary<string,object>{{"stable",crossTimelineStable}});
                Dictionary<string,object> agendaMatter=agendaRows.FirstOrDefault()??new Dictionary<string,object>();string agendaMatterId=ReadString(agendaMatter,"matter_id","");long agendaMatterRevision=ReadLong(agendaMatter,"revision",0);Dictionary<string,object> staleStart=CourtMatterStartApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","start_stale"},{"expectedRevision",agendaMatterRevision+5},{"matterId",agendaMatterId},{"playerHeroStringId","player"}});Dictionary<string,object> goodStart=CourtMatterStartApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","start_good"},{"expectedRevision",agendaMatterRevision},{"matterId",agendaMatterId},{"playerHeroStringId","player"}});Dictionary<string,object> staleRespond=CourtMatterRespondApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","respond_stale"},{"expectedRevision",ReadLong(goodStart,"revision",0)+5},{"matterId",agendaMatterId},{"playerHeroStringId","player"}});add("matter_revision_guards",ReadString(staleStart,"error","")=="revision_conflict"&&ReadBool(goodStart,"ok",false)&&ReadString(staleRespond,"error","")=="revision_conflict","Start and dialogue mutations reject stale revisions before dialogue generation or state changes.",new Dictionary<string,object>{{"staleStart",staleStart},{"goodStart",goodStart},{"staleRespond",staleRespond}});
                long talkingRevision = ReadLong(goodStart, "revision", -1);
                var speechTurn = TestDict("campaignId", campaign, "timelineId", timeline, "commandId", "speech_only_reply",
                    "expectedRevision", talkingRevision, "matterId", agendaMatterId, "playerHeroStringId", "player");
                int dialogueCalls = 0;
                Dictionary<string, object> Speak(Dictionary<string, object> _) {
                    dialogueCalls++;
                    return TestDict("ok", true, "reply", "I agree.", "conversationExchange",
                        TestDict("acceptedUnit", TestDict("outputContract", DialogueService.OllamaDelimitedSpeechContract)));
                }
                var words = CourtMatterRespondApi(speechTurn, Speak);
                var repeatedWords = CourtMatterRespondApi(speechTurn, Speak);
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    var current = ReadCourtMatter(connection, ReadCourtContext(speechTurn), agendaMatterId);
                    add("speech_only_replay_preserves_court_phase", dialogueCalls == 1 && ReadBool(words, "ok", false)
                        && ReadBool(repeatedWords, "idempotentReplay", false) && ReadString(repeatedWords, "reply", "") == "I agree."
                        && ReadString(current, "state", "") == ReadString(ReadDictionary(goodStart, "matter"), "state", "missing")
                        && ReadLong(current, "revision", -1) == talkingRevision,
                        "Speech-only dialogue displays and replays without advancing the matter.", words);
                }
                speechTurn["commandId"] = "ordinary_reply_after_speech";
                var ordinaryReply = CourtMatterRespondApi(speechTurn, _ => TestDict("ok", true, "reply", "Let us decide."));
                add("ordinary_reply_after_speech_only_advances_court", ReadBool(ordinaryReply, "ok", false)
                    && ReadLong(ordinaryReply, "revision", -1) == talkingRevision + 1, "A later ordinary turn advances the same matter.", ordinaryReply);
                Dictionary<string,object> obligation=CourtObligationUpsertApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","obligation"},{"expectedRevision",0},{"obligationId","ob_test"},{"owedBy","player"},{"owedTo","lord"},{"description","Keep the oath"},{"dueDay",20d},{"terms",new Dictionary<string,object>{{"gold",1000}}},{"knownBy",new List<object>{"player","lord"}},{"visibility","private"},{"worldDay",10d},{"playerHeroStringId","player"}});string termsHash=ReadString(obligation,"termsHash","");Dictionary<string,object> wrong=CourtObligationResolveApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","resolve_wrong"},{"expectedRevision",1},{"obligationId","ob_test"},{"termsHash","wrong"},{"status","resolved"},{"worldDay",11d}});Dictionary<string,object> right=CourtObligationResolveApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","resolve_right"},{"expectedRevision",1},{"obligationId","ob_test"},{"termsHash",termsHash},{"status","resolved"},{"worldDay",11d}});add("obligation_terms_hash",!ReadBool(wrong,"ok",true)&&ReadBool(right,"ok",false),"Obligations reject stale terms and resolve only with the canonical hash.",new Dictionary<string,object>{{"wrong",wrong},{"right",right}});
                CourtObligationUpsertApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","gold_promise"},{"expectedRevision",0},{"obligationId","ob_gold"},{"owedBy","player"},{"owedTo","lord"},{"description","Pay the promised gold"},{"dueDay",20d},{"terms",new Dictionary<string,object>{{"goldAmount",1000}}},{"knownBy",new List<object>{"player","lord"}},{"visibility","private"},{"worldDay",10d},{"playerHeroStringId","player"}});Dictionary<string,object> promiseHome=CourtHomeApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"playerHeroStringId","player"},{"worldDay",10d}});Dictionary<string,object> promiseMatter=ReadDictionaryList(promiseHome,"peopleMatters").FirstOrDefault(x=>ReadString(x,"source_key","")=="obligation:ob_gold")??new Dictionary<string,object>();Dictionary<string,object> fulfillOption=CourtJsonList(ReadString(promiseMatter,"options_json","[]")).FirstOrDefault(x=>ReadString(x,"optionId","")=="fulfill")??new Dictionary<string,object>();Dictionary<string,object> fulfill=CourtMatterResolveApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","fulfill_gold"},{"expectedRevision",ReadLong(promiseMatter,"revision",0)},{"matterId",ReadString(promiseMatter,"matter_id","")},{"optionId","fulfill"},{"termsHash",ReadString(fulfillOption,"termsHash","")},{"worldDay",11d},{"playerHeroStringId","player"}});Dictionary<string,object> fulfillReport=CourtMatterResolveApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","fulfill_gold_report"},{"expectedRevision",ReadLong(fulfill,"revision",0)},{"matterId",ReadString(promiseMatter,"matter_id","")},{"executionStatus","completed"},{"nativeReceipt",new Dictionary<string,object>{{"ok",true}}},{"worldDay",11d},{"playerHeroStringId","player"}});Dictionary<string,object> obligationRows=CourtObligationsQueryApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"playerHeroStringId","player"}});add("obligation_fulfillment_receipt",ReadDictionaryList(fulfill,"nativeActions").Any(x=>ReadString(x,"type","")=="transfer_gold")&&ReadBool(fulfillReport,"ok",false)&&ReadDictionaryList(obligationRows,"obligations").Any(x=>ReadString(x,"obligation_id","")=="ob_gold"&&ReadString(x,"status","")=="resolved"),"Gold promises become coded matters and resolve only after a native execution receipt.",new Dictionary<string,object>{{"validation",fulfill},{"report",fulfillReport}});
                CourtPlotUpsertApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","plot"},{"expectedRevision",0},{"plotId","plot_secret"},{"plotType","scheme"},{"directorHeroStringId","lord"},{"targetStringId","player"},{"knownBy",new List<object>{"lord"}},{"hiddenFrom",new List<object>{"player"}},{"visibility","private"},{"worldDay",10d}});Dictionary<string,object> plots=CourtPlotsQueryApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"playerHeroStringId","player"}});add("plot_knowledge_safety",ReadDictionaryList(plots,"plots").Count==0,"Undiscovered plots remain hidden from the player-facing query.",plots);
                Dictionary<string,object> office=CourtOfficeAssignApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","spymaster"},{"expectedRevision",0},{"office","spymaster"},{"heroStringId","spy"},{"worldDay",10d},{"eligibility",new Dictionary<string,object>{{"isAdult",true},{"isFree",true},{"inCourtScope",true}}}});add("office_eligibility_and_receipt",ReadBool(office,"ok",false)&&ReadDictionaryList(office,"nativeActions").Count==1,"Major office assignment validates native eligibility and emits one receipt-backed action.",office);
                Dictionary<string,object> economicLegacy=CourtOfficeAssignApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","economic_legacy"},{"expectedRevision",0},{"office","treasurer"},{"heroStringId","economic_lord"},{"worldDay",10d},{"eligibility",new Dictionary<string,object>{{"isAdult",true},{"isFree",true},{"inCourtScope",true}}}});
                Dictionary<string,object> foreignLegacy=CourtOfficeAssignApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","foreign_legacy"},{"expectedRevision",0},{"office","chancellor"},{"heroStringId","foreign_lord"},{"worldDay",10d},{"eligibility",new Dictionary<string,object>{{"isAdult",true},{"isFree",true},{"inCourtScope",true}}}});
                Dictionary<string,object> duplicateSeat=CourtOfficeAssignApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","duplicate_seat"},{"expectedRevision",1},{"office","economicadvisor"},{"heroStringId","foreign_lord"},{"worldDay",10d},{"eligibility",new Dictionary<string,object>{{"isAdult",true},{"isFree",true},{"inCourtScope",true}}}});
                add("royal_council_office_aliases_and_uniqueness",ReadBool(economicLegacy,"ok",false)&&ReadBool(foreignLegacy,"ok",false)&&!ReadBool(duplicateSeat,"ok",true)&&CourtCanonicalOffice("treasurer")=="economicadvisor"&&CourtCanonicalOffice("chancellor")=="foreignadvisor","Legacy office strings canonicalize without changing the two persisted office identities, and one hero cannot occupy two Royal Council seats.",new Dictionary<string,object>{{"economic",economicLegacy},{"foreign",foreignLegacy},{"duplicate",duplicateSeat}});
                Dictionary<string,object> boundedWar=RoyalCouncilBoundPacket("war",new Dictionary<string,object>{{"wars",new List<object>{"realm_a"}},{"treasury",999},{"operations",new List<object>{"secret"}}});
                Dictionary<string,object> boundedSpy=RoyalCouncilBoundPacket("spymaster",new Dictionary<string,object>{{"operations",new List<object>{"known"}},{"wars",new List<object>{"hidden"}},{"treasury",999}});
                add("royal_council_domain_packets",boundedWar.ContainsKey("wars")&&!boundedWar.ContainsKey("treasury")&&!boundedWar.ContainsKey("operations")&&boundedSpy.ContainsKey("operations")&&!boundedSpy.ContainsKey("wars")&&!boundedSpy.ContainsKey("treasury"),"Each Royal Council advisor packet drops every unauthorized domain before prompting or persistence.",new Dictionary<string,object>{{"war",boundedWar},{"spymaster",boundedSpy}});
                Dictionary<string,object> regent=CourtRegentAssignApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","regent"},{"expectedRevision",0},{"heroStringId","spy"},{"worldDay",10d},{"eligibility",new Dictionary<string,object>{{"isAdult",true},{"isFree",true},{"inCourtScope",true}}}});Dictionary<string,object> homeWithRegent=CourtHomeApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"playerHeroStringId","player"}});add("regent_is_separate_assignment",ReadBool(regent,"ok",false)&&ReadString(ReadDictionary(homeWithRegent,"regent"),"hero_id","")=="spy","A hero may be Regent independently of a major office; the assignment is timeline-aware and visible at court.",new Dictionary<string,object>{{"regent",regent},{"home",homeWithRegent}});
                Dictionary<string,object> intelligence=CourtIntelligenceStartApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","intel"},{"operationType","investigate_claim"},{"targetType","matter"},{"targetStringId","claim"},{"durationDays",1d},{"risk",0.25d},{"worldDay",10d}});add("intelligence_cost_duration_risk",ReadBool(intelligence,"ok",false),"Intelligence operation starts only with an appointed Spymaster and coded duration/risk.",intelligence);
                Dictionary<string,object> ambassador=CourtAmbassadorAssignApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","amb"},{"heroStringId","envoy"},{"targetKingdomStringId","foreign"},{"travelDays",2d},{"worldDay",10d},{"eligibility",new Dictionary<string,object>{{"isAdult",true},{"isFree",true},{"inCourtScope",true}}}});add("ambassador_persistent_posting",ReadBool(ambassador,"ok",false),"Ambassador posting is a persistent abstraction with travel time and no map party.",ambassador);
                Dictionary<string,object> ambassadorMission=CourtAmbassadorMissionApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","amb_mission"},{"expectedRevision",1},{"postingId",ReadString(ambassador,"recordId","")},{"missionType","improve_relations"},{"missionTerms",new Dictionary<string,object>()},{"termsHash",CourtHash(CourtCanonicalJson(new Dictionary<string,object>()))},{"worldDay",10d}});Dictionary<string,object> tick=CourtSessionTickApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","tick13"},{"expectedRevision",2},{"sessionId",session},{"state","sitting"},{"worldDay",13d},{"playerHeroStringId","player"}});Dictionary<string,object> homeAfterTick=CourtHomeApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"playerHeroStringId","player"},{"worldDay",13d}});Dictionary<string,object> operationRow=ReadDictionaryList(homeAfterTick,"operations").FirstOrDefault()??new Dictionary<string,object>();add("intelligence_uncertainty_completion",ReadBool(tick,"ok",false)&&DialogueService.ContainsAny(ReadString(operationRow,"status",""),"completed","exposed")&&ReadDouble(operationRow,"confidence",1d)<1d,"Completed intelligence remains provenance- and confidence-limited and may be exposed.",operationRow);add("ambassador_mission_native_progress",ReadBool(ambassadorMission,"ok",false)&&ReadDictionaryList(tick,"nativeActions").Any(x=>ReadString(x,"type","")=="change_relation"),"Improve-relations postings emit a bounded idempotent native effect on the reporting cadence.",tick);
                Dictionary<string,object> transfer=new Dictionary<string,object>{{"sourceSettlementStringId","a"},{"targetSettlementStringId","b"},{"itemStringId","grain"},{"amount",25},{"goldAmount",0},{"vassalConsentGranted",true}};string transferHash=CourtHash(CourtCanonicalJson(transfer));Dictionary<string,object> badSupply=CourtSupplyValidateApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","supply_bad"},{"termsHash","bad"},{"transfer",transfer}});Dictionary<string,object> goodSupply=CourtSupplyValidateApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","supply_good"},{"termsHash",transferHash},{"transfer",transfer}});add("supply_terms_atomic_command",!ReadBool(badSupply,"ok",true)&&ReadBool(goodSupply,"ok",false)&&ReadDictionaryList(goodSupply,"nativeActions").Count==1,"Supply mutations reject stale terms and emit one atomic native transfer action.",new Dictionary<string,object>{{"bad",badSupply},{"good",goodSupply}});
                Dictionary<string,object> nativeAction=new Dictionary<string,object>{{"type","fund_construction"},{"settlementStringId","town_test"},{"goldAmount",5000}};string nativeHash=CourtHash(CourtCanonicalJson(nativeAction));Dictionary<string,object> nativeValidated=CourtNativeActionValidateApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","native_fund"},{"termsHash",nativeHash},{"nativeAction",nativeAction}});add("native_action_hash_boundary",ReadBool(nativeValidated,"ok",false)&&ReadDictionaryList(nativeValidated,"nativeActions").Count==1,"Governor, gift, and construction actions cross a canonical hash and command-id boundary before native revalidation.",nativeValidated);
                Dictionary<string,object> worldAction=new Dictionary<string,object>{{"actionId","court_plan"},{"typeValue",100},{"source","court_player_plan"},{"actorHeroStringId","commander"},{"targetSettlementStringId","town"}};string worldHash=CourtHash(CourtCanonicalJson(worldAction));Dictionary<string,object> validatedPlan=CourtWorldActionValidateApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","world_plan"},{"termsHash",worldHash},{"worldAction",worldAction}});add("world_action_validation_boundary",ReadBool(validatedPlan,"ok",false)&&ReadDictionaryList(validatedPlan,"nativeActions").Count==1,"Military and diplomatic plans cross a hashed server boundary before the existing native validator/executor.",validatedPlan);
                Dictionary<string,object> diplomacyWorld=new Dictionary<string,object>{{"playerKingdomId","player_kingdom"},{"kingdoms",new List<object>{new Dictionary<string,object>{{"kingdomId","player_kingdom"},{"leaderHeroId","player"},{"isPlayerKingdom",true}},new Dictionary<string,object>{{"kingdomId","foreign"},{"leaderHeroId","foreign_ruler"},{"isPlayerKingdom",false}}}}};Dictionary<string,object> invalidDiplomacyAction=new Dictionary<string,object>{{"command","sign_trade_agreement"},{"actorKingdomStringId","foreign"},{"actorHeroStringId","foreign_ruler"},{"targetKingdomStringId","player_kingdom"},{"targetHeroStringId","player"},{"terms",new Dictionary<string,object>()}};Dictionary<string,object> invalidDiplomacy=CourtDiplomacyProposeApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"commandId","invalid_player_actor"},{"worldAction",invalidDiplomacyAction},{"worldSnapshot",diplomacyWorld},{"termsHash",CourtHash(CourtCanonicalJson(invalidDiplomacyAction))},{"playerHeroStringId","player"}});add("diplomacy_never_answers_for_player",!ReadBool(invalidDiplomacy,"ok",true)&&ReadString(invalidDiplomacy,"error","").Contains("player's current royal court"),"The proposal endpoint rejects any attempt to make the NPC director act or answer for the player ruler.",invalidDiplomacy);
                bool rollTimelines=false;using(ReignDbConnection c=ReignDatabase.OpenCampaignConnection(campaign)){RelationshipsService.EnsureRelationshipDirectorSchema(c);long ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();CourtStore.InsertMarriageEvaluations(c, new Dictionary<string,object>{{"ts",ts},{"timeline",timeline}});CourtStore.InsertMarriageLeaderRolls(c, new Dictionary<string,object>{{"ts",ts}});rollTimelines=ReadInt(CourtStore.CountMarriageLeaderRolls(c).FirstOrDefault(),"count",0)==2;}Dictionary<string,object> marriageHome=CourtHomeApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId",timeline},{"playerHeroStringId","player"},{"worldDay",13d}});add("marriage_queue_materialized",ReadDictionaryList(marriageHome,"peopleMatters").Any(x=>ReadString(x,"source_key","")=="marriage_evaluation:mar_test"),"player_court_pending marriage evaluations become private Subjects/court matters with coded choices.",marriageHome);add("marriage_roll_timeline_isolation",rollTimelines,"Marriage director cadence records are isolated by timeline as well as leader and period.",new Dictionary<string,object>{{"isolated",rollTimelines}});
                Dictionary<string,object> otherTimeline=CourtHomeApi(new Dictionary<string,object>{{"campaignId",campaign},{"timelineId","older_branch"},{"playerHeroStringId","player"},{"worldDay",10d}});add("timeline_isolation",ReadDictionaryList(otherTimeline,"dailyAgenda").Count==0,"An older timeline cannot see future court matters.",otherTimeline);
                AppendForeignAmbassadorSelfTests(results,add,campaign,timeline,session);
                foreach(Dictionary<string,object> row in DialogueService.RunDialogueIntegrityAssertions())
                    add(ReadString(row,"name","dialogue_integrity"),ReadBool(row,"passed",false),ReadString(row,"detail","Dialogue integrity assertion."),row);
                foreach(Dictionary<string,object> row in WorldSimulationService.RunDialogueActionAuthorityAssertions())
                    add(ReadString(row,"name","dialogue_action_authority"),ReadBool(row,"passed",false),ReadString(row,"detail","Dialogue action authority assertion."),row);
                CastleChatSelfTests.Append(results);
                CastleSceneImageContractSelfTests.Append(results);
                FamilyChambersSelfTests.Append(results);
                AppendCourtLifeInterpretationTests(results);
                AppendCourtLifeCreatorProfileTests(results, campaign);
                AppendCourtLifeResolutionContinuityTests(results, campaign);
                WarCouncilScrollSelfTests.Append(results);
                VerifyOwnedCourtSupply(campaign, timeline, add);
            }
            catch(Exception ex){add("court_self_test_exception",false,"Court self-test threw: "+ex.Message,ex.ToString());}
            finally{try{string root=Path.GetFullPath(Path.Combine(Program.DataDir,"campaigns"))+Path.DirectorySeparatorChar;string target=Path.GetFullPath(path??"");if(target.StartsWith(root,StringComparison.OrdinalIgnoreCase)&&Path.GetFileName(target).StartsWith("__court_self_test_",StringComparison.OrdinalIgnoreCase)&&Directory.Exists(target))Directory.Delete(target,true);}catch{}}
            return results;
        }
#endif
    }
}
