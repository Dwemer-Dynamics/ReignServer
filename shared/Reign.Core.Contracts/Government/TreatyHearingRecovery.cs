using System;
using System.Collections;
using System.Linq;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Reign.Core.Contracts.Government
{
    // A closure is evidence about an existing action only. It never carries an executable action.
    public static class TreatyHearingRecovery
    {
        public const string ResultCode = "government_hearing_invalidated";
        public const string Message = "The original action was lost before the government vote. The hearing closed without authorization.";
        public const string Director = "world_diplomacy_director";

        private static object? Value(Row? row, string key) =>
            row != null && row.TryGetValue(key, out var value) ? value : null;
        private static string? Text(Row? row, string key) => Value(row, key) as string;
        private static bool EmptyList(Row row, string key) => Value(row, key) is IList list && list.Count == 0;
        private static string? Diagnostic(Row result, string name)
        {
            if (!(Value(result, "diagnostics") is IList entries)) return null;
            var matches = entries.OfType<Row>().Where(d => Text(d, "key") == name).Take(2).ToArray();
            return matches.Length == 1 ? Text(matches[0], "value") : null;
        }

        public static bool IsAwaitingGovernment(Row action) =>
            Text(action, "status") == "executing" && Value(action, "record") is Row record
            && Text(record, "source") == Director && Value(action, "report") is Row report
            && Value(report, "result") is Row result && Text(result, "resultCode") == "government_hearing_pending";

        // A live hearing can legitimately wait many days. Only flag a gap in the normal
        // quarter-day progress reports and native attempts. This never authorizes a write.
        public static bool MissingProgress(double day, double lastReport, double lastNativeAttempt) =>
            lastReport >= 0 && day > Math.Max(lastReport, lastNativeAttempt) + 1d;

        public static bool TryRetire(string campaign, string timeline, Row receipt, Row action, Row diplomaticEvent,
            double day, long timestamp)
        {
            if (!Matches(campaign, timeline, receipt, action, diplomaticEvent)) return false;
            var id = action["id"];
            var business = receipt["governmentBusinessId"];
            var record = (Row)action["record"];
            var result = new Row
            {
                ["actionId"] = id, ["type"] = record["type"], ["status"] = "obsolete",
                ["success"] = false, ["completed"] = true, ["retryable"] = false,
                ["resultCode"] = ResultCode, ["outcome"] = "obsolete", ["failureKind"] = "stale_world_state",
                ["attemptCount"] = 0, ["effects"] = Array.Empty<object>(), ["changedEntities"] = Array.Empty<object>(),
                ["diagnostics"] = new[]
                {
                    new Row { ["key"] = "governmentBusinessId", ["value"] = business },
                    new Row { ["key"] = "governmentStatus", ["value"] = "invalidated" }
                }
            };
            action["status"] = "obsolete";
            action["reportTs"] = timestamp;
            action["report"] = new Row
            {
                ["campaignId"] = campaign, ["timelineId"] = timeline, ["worldDay"] = day,
                ["actionId"] = id, ["serverActionId"] = id, ["type"] = record["type"], ["source"] = Director,
                ["status"] = "obsolete", ["message"] = Message, ["attemptCount"] = 0, ["result"] = result
            };
            diplomaticEvent["executionStatus"] = "obsolete";
            diplomaticEvent["executionError"] = Message;
            diplomaticEvent["governmentResolution"] = ResultCode;
            diplomaticEvent["governmentBusinessId"] = business;
            return true;
        }

        private static bool Matches(string campaign, string timeline, Row receipt, Row action, Row diplomaticEvent)
        {
            var id = Text(receipt, "actionId");
            var business = Text(receipt, "governmentBusinessId");
            if (string.IsNullOrWhiteSpace(campaign) || string.IsNullOrWhiteSpace(timeline)
                || !Guid.TryParseExact(id, "N", out _) || string.IsNullOrWhiteSpace(business)
                || Text(receipt, "governmentStatus") != "invalidated"
                || !(Value(receipt, "identity") is Row identity) || identity.Count != 12
                || !(Value(identity, "type") is int type) || (type != 8 && type != 11)
                || !IsAwaitingGovernment(action) || Text(action, "id") != id
                || Text(action, "campaignId") != campaign) return false;

            var record = (Row)action["record"];
            var report = (Row)action["report"];
            var result = (Row)report["result"];
            string actionType = type == 8 ? "DiplomacySignTradeAgreement" : "DiplomacySignDefensivePact";
            string command = type == 8 ? "sign_trade_agreement" : "sign_defensive_pact";
            if (Text(action, "command") != command || Text(record, "command") != command
                || Text(record, "executionSnapshotJson") != "{}" || !Equals(Value(record, "requiresAcceptance"), false)
                || Text(report, "timelineId") != timeline || Text(report, "status") != "executing"
                || !Equals(Value(report, "attemptCount"), 0) || Text(result, "actionId") != id
                || Text(result, "type") != actionType || Text(result, "status") != "executing"
                || !Equals(Value(result, "attemptCount"), 0) || Text(result, "outcome") != "progress"
                || !Equals(Value(result, "success"), true) || !Equals(Value(result, "completed"), false)
                || !EmptyList(result, "effects") || !EmptyList(result, "changedEntities")
                || Diagnostic(result, "governmentBusinessId") != business
                || Diagnostic(result, "governmentKingdomId") != Text(identity, "actorKingdom")
                || !(Diagnostic(result, "governmentStatus") is "queued" or "presented" or "hearing")
                || string.IsNullOrWhiteSpace(Text(identity, "terms")) || Text(record, "termsJson") != Text(identity, "terms")
                || Text(identity, "actorKingdom") == Text(identity, "targetKingdom")
                || Text(identity, "negotiation") != "" || Text(identity, "authorization") != ""
                || Text(identity, "termsHash") != "" || Text(identity, "targetSettlement") != "") return false;

            foreach (var source in new[] { record, report })
            {
                if (Text(source, "actionId") != id || Text(source, "serverActionId") != id
                    || Text(source, "type") != actionType || Text(source, "campaignId") != campaign
                    || Text(source, "source") != Director || Text(source, "executionPhase") != "idle"
                    || Text(source, "authorizationMode") != "" || Text(source, "negotiationId") != ""
                    || Text(source, "termsHash") != "" || Text(source, "targetSettlementStringId") != "") return false;
                foreach (string key in new[] { "actorKingdom", "targetKingdom", "actorHero", "targetHero", "actorClan", "targetClan" })
                    if (string.IsNullOrWhiteSpace(Text(identity, key)) || Text(source, key + "StringId") != Text(identity, key))
                        return false;
            }

            var correlation = Text(action, "correlationId");
            if (string.IsNullOrWhiteSpace(correlation) || Text(record, "correlationId") != correlation
                || Text(diplomaticEvent, "correlationId") != correlation || Text(diplomaticEvent, "actionId") != id
                || Text(diplomaticEvent, "campaignId") != campaign || Text(diplomaticEvent, "timelineId") != timeline
                || Text(diplomaticEvent, "command") != command || !Equals(Value(diplomaticEvent, "accepted"), true)
                || !Equals(Value(diplomaticEvent, "announcementReady"), false)
                || !Equals(Value(diplomaticEvent, "delivered"), false) || !Equals(Value(diplomaticEvent, "acknowledged"), false)
                || diplomaticEvent.ContainsKey("consequenceRecorded") || diplomaticEvent.ContainsKey("relationshipFeedbackRecorded"))
                return false;
            foreach (string key in new[] { "actorKingdom", "targetKingdom", "actorHero", "targetHero" })
                if (Text(diplomaticEvent, key + "Id") != Text(identity, key)) return false;

            // The event is written first. A retry may finish that exact interrupted pair.
            return Text(diplomaticEvent, "executionStatus") == "executing"
                || (Text(diplomaticEvent, "executionStatus") == "obsolete"
                    && Text(diplomaticEvent, "governmentResolution") == ResultCode
                    && Text(diplomaticEvent, "governmentBusinessId") == business);
        }
    }
}
