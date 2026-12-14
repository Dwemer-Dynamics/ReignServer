using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Shared;

namespace ReignServer
{
    internal static partial class RelationshipsService
    {
        private static List<Dictionary<string, object>> RunCorrespondenceTransitAssertions()
        {
            var results = new List<Dictionary<string, object>>();
            void Check(string id, bool pass, object data = null) => results.Add(TestDict("caseId", "courier_" + id,
                "passed", pass, "summary", id, "data", data));
            bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1e-8d;
            Check("quarter_observed_gavene_route", Near(CorrespondenceTransitPolicy.NewTransitDays(5.3893225703d), 1.347330642575d));
            Check("quarter_floor_and_default", Near(CorrespondenceTransitPolicy.NewTransitDays(0.25d), 0.0625d)
                && Near(CorrespondenceTransitPolicy.NewTransitDays(3d), 0.75d));
            Check("urgent_stays_immediate", CorrespondenceTransitPolicy.NewTransitDays(3d, true) == 0d);
            Check("travel_control_range_and_relative_speed", Near(CorrespondenceTransitPolicy.NewTransitDays(3d, false, .25d), .1875d)
                && Near(CorrespondenceTransitPolicy.NewTransitDays(3d, false, 4d), 3d)
                && CorrespondenceTransitPolicy.NewTransitDays(3d, true, 4d) == 0d);
            Check("version_one_parent_retains_unscaled_base", Near(CorrespondenceTransitPolicy.ReplyBaseDays(1, 3d, .75d), 3d));
            Check("invalid_estimate_has_finite_fallback", Near(CorrespondenceTransitPolicy.NewTransitDays(double.NaN), 0.75d)
                && Near(CorrespondenceTransitPolicy.NewTransitDays(double.PositiveInfinity), 0.75d));
            double hour = 91133d * 24d;
            Check("hourly_at_large_native_dates", Enumerable.Range(1, 24).All(i => CorrespondenceTransitPolicy.ShouldPollAtHour(hour + i, hour + i - 1)));
            Check("same_hour_dedup_and_rewind", !CorrespondenceTransitPolicy.ShouldPollAtHour(hour + 0.6d, hour + 0.1d)
                && CorrespondenceTransitPolicy.ShouldPollAtHour(hour - 1d, hour)
                && CorrespondenceTransitPolicy.ShouldPollAtHour(hour, double.NegativeInfinity));

            string campaign = "courier_test_" + Guid.NewGuid().ToString("N");
            try
            {
                string originalId, replyId;
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    EnsureRelationshipAndCorrespondenceSchema(connection);
                    var letter = InsertLetter(connection, "sender", "Sender", "player", "Player", "Come through the western gate.",
                        "npc_initiated", "fixture", "", "a", "b", 100d, 105.3893225703d,
                        TestDict("transitPolicyVersion", 99, "baseTransitDays", 0.01d));
                    originalId = ReadString(letter, "letterId", "");
                    var persisted = RelationshipsSelfTestStore.SelectLetters2(connection, TestDict("id", originalId)).Single();
                    Check("dispatch_persists_authoritative_unscaled_base", Near(ReadDouble(persisted, "base_transit_days", 0d), 5.3893225703d)
                        && ReadInt(persisted, "transit_policy_version", 0) == CorrespondenceTransitPolicy.Version
                        && Near(ReadDouble(persisted, "delivery_day", 0d), 101.347330642575d));
                    double replyBase = CorrespondenceTransitPolicy.ReplyBaseDays(ReadInt(persisted, "transit_policy_version", 0),
                        ReadDouble(persisted, "base_transit_days", 0d), ReadDouble(persisted, "delivery_day", 0d) - ReadDouble(persisted, "dispatch_day", 0d));
                    var reply = InsertLetter(connection, "player", "Player", "sender", "Sender", "I will return through that gate.",
                        "npc_reply", "fixture", originalId, "b", "a", 102d, 102d + replyBase, TestDict());
                    replyId = ReadString(reply, "letterId", "");
                    Check("reply_does_not_compound_quartering", Near(ReadDouble(reply, "deliveryDay", 0d) - 102d, 1.347330642575d));
                    var retry = InsertLetter(connection, "player", "Player", "sender", "Sender", "A retried draft.",
                        "npc_reply", "fixture", originalId, "b", "a", 103d, 110d, TestDict());
                    Check("retry_keeps_same_letter_and_eta", ReadBool(retry, "replayed", false) && ReadString(retry, "letterId", "") == replyId
                        && Near(ReadDouble(retry, "deliveryDay", 0d), ReadDouble(reply, "deliveryDay", 0d)));
                    // Fixture representing a pre-upgrade row: schema extension
                    // must not retime it, including after another connection.
                    RelationshipsSelfTestStore.UpdateLetters(connection, TestDict("id", originalId));
                    EnsureRelationshipAndCorrespondenceSchema(connection);
                    persisted = RelationshipsSelfTestStore.SelectLetters2(connection, TestDict("id", originalId)).Single();
                    Check("legacy_inflight_eta_unchanged", Near(ReadDouble(persisted, "delivery_day", 0d), 105.3893225703d));
                    double legacyReplyBase = CorrespondenceTransitPolicy.ReplyBaseDays(0, 0d, 5.3893225703d);
                    Check("reply_to_legacy_parent_uses_new_speed_once", Near(CorrespondenceTransitPolicy.NewTransitDays(legacyReplyBase), 1.347330642575d));
                    foreach (string source in new[] { "player", "npc_initiated", "npc_introduction", "relationship_development", "court_economic_transfer" })
                    {
                        var item = InsertLetter(connection, "writer_" + source, source, "player", "Player", "A complete accepted letter.", source, "route", "", "a", "b", 200d, 203d, TestDict());
                        Check("central_policy_" + source, Near(ReadDouble(item, "deliveryDay", 0d), 200.75d));
                    }
                    var urgent = InsertLetter(connection, "commander", "Commander", "player", "Player", "Urgent report.",
                        "campaign_command_urgent_report", "urgent", "", "a", "b", 200d, 203d, TestDict());
                    Check("central_policy_urgent", ReadDouble(urgent, "deliveryDay", -1d) == 200d);
                    var scaled = InsertLetter(connection, "scaled", "Scaled", "player", "Player", "Slower courier.",
                        "npc_initiated", "scaled", "", "a", "b", 300d, 303d, TestDict(), 2d);
                    var persistedScaled = RelationshipsSelfTestStore.SelectLetters2(connection, TestDict("id", ReadString(scaled, "letterId", ""))).Single();
                    double scaledBase = CorrespondenceTransitPolicy.ReplyBaseDays(ReadInt(persistedScaled, "transit_policy_version", 0),
                        ReadDouble(persistedScaled, "base_transit_days", 0), 1.5d);
                    var fasterReply = InsertLetter(connection, "player", "Player", "scaled", "Scaled", "Faster return.",
                        "npc_reply", "scaled", ReadString(scaled, "letterId", ""), "b", "a", 302d, 302d + scaledBase, TestDict(), .5d);
                    var scaledReplay = InsertLetter(connection, "player", "Player", "scaled", "Scaled", "Retry.",
                        "npc_reply", "scaled", ReadString(scaled, "letterId", ""), "b", "a", 303d, 306d, TestDict(), 4d);
                    Check("new_multiplier_persists_without_compounding_or_retiming", Near(ReadDouble(scaled, "deliveryDay", 0), 301.5d)
                        && Near(ReadDouble(fasterReply, "deliveryDay", 0), 302.375d)
                        && Near(ReadDouble(scaledReplay, "deliveryDay", 0), 302.375d)
                        && ReadBool(scaledReplay, "replayed", false));
                }
                var proposal = TestDict("campaignId", campaign, "senderId", "rhydan", "recipientId", "player",
                    "source", "reign_marriage_offer", "reason", "offer_rhydan", "timelineId", "main",
                    "body", Reign.Relationships.MarriageInvitationText.Render("Rhydan", "Michael", "my daughter Owelis", "you", false, true),
                    "composeMarriageInvitation", true, "dispatchDay", 190d, "deliveryDay", 194d);
                int calls = 0;
                string Offline(Dictionary<string, object> _) { calls++; throw new TimeoutException(); }
                var first = DispatchMarriageInvitation(proposal, Offline);
                var replay = DispatchMarriageInvitation(proposal, Offline);
                Check("marriage_provider_failure_sends_once", calls == 1 && ReadBool(first, "ok", false)
                    && ReadBool(replay, "deduplicated", false) && ReadString(first, "letterId", "") == ReadString(replay, "letterId", "-")
                    && Near(ReadDouble(first, "deliveryDay", 0), ReadDouble(replay, "deliveryDay", -1)));
                var context = InvitationContext(TestDict("heroA", TestDict("fatherId", "rhydan",
                    "skills", TestDict("riding", 135, "steward", 44, "private", 150)),
                    "heroB", TestDict("heroStringId", "player"), "marriageTerms", TestDict("fee", 1933)), "rhydan", "player",
                    TestDict("nativeVoice", "ironic", "socialMask", "hidden"), TestDict("valor", 1),
                    TestDict("dreams", new[] { "private home" }), TestDict("trust", -10));
                string visible = Json.Serialize(context);
                Check("marriage_style_excludes_private_payload", visible.Contains("ironic") && visible.Contains("guarded")
                    && visible.Contains("child") && visible.Contains("self") && !visible.Contains("hidden")
                    && visible.Contains("riding") && !visible.Contains("steward") && !visible.Contains("135")
                    && !visible.Contains("1933") && !visible.Contains("private"));
                const string originalAppeal = "I hope the road between our halls might wear smooth beneath the feet of guests. " +
                    "Could a marriage find a better measure of its worth?";
                var answer = TestDict("appeal", originalAppeal);
                string prose = ReadMarriageAppeal(Json.Serialize(answer));
                answer["terms"] = "Rhydan receives 1933 denars";
                Check("marriage_original_prose_survives", prose == originalAppeal);
                Check("marriage_draft_is_closed_to_terms",
                    ReadMarriageAppeal(Json.Serialize(TestDict("appeal", originalAppeal + " I hope you pay me in gold."))) == ""
                    && ReadMarriageAppeal(Json.Serialize(answer)) == "" && ReadMarriageAppeal("not json") == "");
                proposal["reason"] = "second_offer";
                var written = DispatchMarriageInvitation(proposal, _ => prose);
                using (var stored = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    var original = RelationshipsStore.SelectLetters9(stored, TestDict("id", ReadString(first, "letterId", ""))).Single();
                    var generated = RelationshipsStore.SelectLetters9(stored, TestDict("id", ReadString(written, "letterId", ""))).Single();
                    Check("marriage_stored_prose_preserves_proposal", ReadString(original, "body", "") == (string)proposal["body"]
                        && ReadString(generated, "body", "") == ((string)proposal["body"]).Replace(Reign.Relationships.MarriageInvitationText.Fallback, prose));
                }
                string invitationId = Guid.NewGuid().ToString("N");
                var invitation = TestDict("campaignId", campaign, "senderId", "unmet_ruler", "recipientId", "player",
                    "source", Reign.Core.Contracts.Actions.ReignRulerRecruitment.LetterSource, "reason", invitationId,
                    "timelineId", "main", "body", "Please come discuss serving as my vassal.", "dispatchDay", 190d,
                    "deliveryDay", 194d);
                var sentInvitation = CorrespondenceSendApi(invitation);
                var resentInvitation = CorrespondenceSendApi(invitation);
                string invitationLetter = ReadString(sentInvitation, "letterId", "");
                Check("ruler_invitation_deduplicates_and_travels", ReadBool(sentInvitation, "ok", false)
                    && invitationLetter.Length > 0 && ReadBool(resentInvitation, "deduplicated", false)
                    && ReadString(resentInvitation, "letterId", "") == invitationLetter
                    && ReadDouble(sentInvitation, "deliveryDay", 0) > 190d);
                invitation["timelineId"] = "stale_timeline";
                Check("ruler_invitation_refuses_stale_timeline", !ReadBool(CorrespondenceSendApi(invitation), "ok", true));

                var reportPayload = TestDict("campaignId", campaign, "senderId", "commander",
                    "senderName", "Lucon", "recipientId", "player", "recipientName", "Nal",
                    "source", "campaign_command_report", "reason", "scout_report_receipt",
                    "body", "I observed no hostile parties nearby. The order is complete.",
                    "orderId", "scout_order", "reportId", "scout_report_receipt",
                    "dispatchDay", 204d, "deliveryDay", 210d);
                var deliveredReport = CorrespondenceSendApi(reportPayload);
                var replayedReport = CorrespondenceSendApi(reportPayload);
                string deliveredId = ReadString(deliveredReport, "letterId", "");
                Check("completion_report_delivered_without_courier_delay", ReadBool(deliveredReport, "ok", false)
                    && ReadString(deliveredReport, "status", "") == "delivered"
                    && ReadDouble(deliveredReport, "deliveryDay", -1d) == 204d && deliveredId.Length > 0);
                Check("completion_report_retry_deduplicates_exact_identity", ReadBool(replayedReport, "deduplicated", false)
                    && ReadString(replayedReport, "letterId", "") == deliveredId
                    && ReadString(replayedReport, "status", "") == "delivered");
                var inbox = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "unrelated_contact" }));
                Check("completion_report_visible_outside_contact_filter", ReadDictionaryList(inbox, "letters")
                    .Any(x => ReadString(x, "letter_id", "") == deliveredId));
                using (var reports = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    Check("completion_report_retry_preserves_one_body", RelationshipsSelfTestStore.SelectLetters3(reports, TestDict()).Count == 1);
                    RelationshipsSelfTestStore.UpdateLetters2(reports, TestDict("id", deliveredId));
                    var guidance = QueueImmediateCampaignOrderGuidanceAction(reports, campaign,
                        TestDict("campaignId", campaign), "player", "commander", "continue");
                    Check("completion_report_cannot_become_guidance_order", guidance.Count == 0);
                }
                var readReplay = CorrespondenceSendApi(reportPayload);
                Check("completion_report_lost_ack_after_read_still_deduplicates",
                    ReadBool(readReplay, "deduplicated", false) && ReadString(readReplay, "letterId", "") == deliveredId
                    && ReadString(readReplay, "status", "") == "read");
                using (var reopened = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    var original = RelationshipsSelfTestStore.SelectLetters2(reopened, TestDict("id", originalId)).Single();
                    var reply = RelationshipsSelfTestStore.SelectLetters2(reopened, TestDict("id", replyId)).Single();
                    Check("reopened_ledger_preserves_both_policy_generations", ReadInt(original, "transit_policy_version", -1) == 0
                        && Near(ReadDouble(original, "delivery_day", 0d), 105.3893225703d)
                        && ReadInt(reply, "transit_policy_version", 0) == CorrespondenceTransitPolicy.Version
                        && Near(ReadDouble(reply, "delivery_day", 0d), 103.347330642575d));
                    RelationshipsSelfTestStore.InsertLetters(reopened);
                }
                var archive = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "bulk", "old_contact" }));
                var summaries = ReadDictionaryList(archive, "contactStates");
                Check("full_history_summary_survives_body_limit", ReadDictionaryList(archive, "letters").Count == 1000
                    && ReadDictionaryList(archive, "letters").All(row => ReadString(row, "sender_id", "") == "player")
                    && summaries.Any(row => ReadString(row, "contactId", "") == "old_contact" && ReadInt(row, "unreadCount", 0) == 1)
                    && !summaries.Any(row => ReadString(row, "contactId", "") == "hidden_contact")
                    && !summaries.Any(row => ReadString(row, "contactId", "") == "other_npc"));
                var oldThread = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "bulk", "old_contact" }, "correspondentId", "old_contact"));
                Check("selected_old_contact_loads_its_own_letters", ReadDictionaryList(oldThread, "letters").Count == 1
                    && ReadString(ReadDictionaryList(oldThread, "letters")[0], "letter_id", "") == "old_unread");
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                    RelationshipsSelfTestStore.UpdateLetters3(connection, TestDict("payload", System.Text.Json.JsonSerializer.Serialize(TestDict("privatePrompt", new string('x', 1000000)))));
                var summariesOnly = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "bulk", "old_contact" }, "summaryOnly", true));
                Check("opening_mailbox_returns_summaries_without_bodies", ReadDictionaryList(summariesOnly, "letters").Count == 0
                    && ReadInt(summariesOnly, "unreadCount", 0) == 1
                    && ReadDictionaryList(summariesOnly, "contactStates").Count == summaries.Count
                    && System.Text.Json.JsonSerializer.Serialize(summariesOnly).Length < 10000);
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                    RelationshipsSelfTestStore.InsertLetters2(connection);
                var marriageInbox = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "bulk" }, "summaryOnly", true));
                var marriageContacts = ReadDictionaryList(marriageInbox, "contactStates");
                var marriageThread = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "bulk" }, "correspondentId", "unmet_leader"));
                Check("arranged_offer_from_unmet_leader_appears_after_delivery",
                    marriageContacts.Any(row => ReadString(row, "contactId", "") == "unmet_leader" && ReadInt(row, "unreadCount", 0) == 1)
                    && !marriageContacts.Any(row => ReadString(row, "contactId", "") == "unmet_other_leader")
                    && ReadDictionaryList(marriageThread, "letters").Select(row => ReadString(row, "letter_id", ""))
                        .SequenceEqual(new[] { "arranged_arrived", "arranged_answer", "arranged_meeting" }));
                var slimThread = CorrespondenceThreadsApi(TestDict("campaignId", campaign, "playerId", "player",
                    "contactIds", new[] { "bulk", "old_contact" }, "correspondentId", "old_contact"));
                var slimLetter = ReadDictionaryList(slimThread, "letters").Single();
                Check("display_projection_excludes_large_private_payload", !slimLetter.ContainsKey("payload_json")
                    && ReadString(slimLetter, "body", "") == "Old unread body"
                    && slimLetter.ContainsKey("read_day") && slimLetter.ContainsKey("delivered_day")
                    && System.Text.Json.JsonSerializer.Serialize(slimThread).Length < 10000);
                var batchRead = CorrespondenceReadApi(TestDict("campaignId", campaign, "playerId", "player", "worldDay", 7000d,
                    "letterIds", new[] { "old_unread", "old_unread", "hidden_mail", "foreign_mail", "missing", "bulk_1001" }));
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    var statuses = RelationshipsSelfTestStore.SelectLetters4(connection);
                    Check("batch_read_is_idempotent_and_recipient_scoped", ReadBool(batchRead, "ok", false)
                        && statuses.Any(row => ReadString(row, "letter_id", "") == "old_unread" && ReadString(row, "status", "") == "read" && ReadDouble(row, "read_day", 0) == 7000d)
                        && statuses.Any(row => ReadString(row, "letter_id", "") == "hidden_mail" && ReadString(row, "status", "") == "in_transit")
                        && statuses.Any(row => ReadString(row, "letter_id", "") == "foreign_mail" && ReadString(row, "status", "") == "delivered")
                        && statuses.Any(row => ReadString(row, "letter_id", "") == "old_unread" && ReadString(row, "payload_json", "").Length > 1000000));
                }
                CorrespondenceReadApi(TestDict("campaignId", campaign, "playerId", "player", "worldDay", 7001d, "letterIds", new[] { "old_unread" }));
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                    Check("batch_read_retry_preserves_original_read_day", ReadDouble(RelationshipsSelfTestStore.SelectLetters5(connection).Single(), "read_day", 0) == 7000d);
            }
            catch (Exception ex) { Check("suite_exception", false, DialogueService.LimitText(ex.ToString(), 2000)); }
            finally { ReignPostgreSqlStorage.DropCampaign(campaign); }
            return results;
        }
    }
}
