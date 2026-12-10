using System;
using System.Collections.Generic;
using System.Linq;

namespace Reign.Core.Contracts.Actions
{
    public sealed class AgreementJournal
    {
        public ActionAgreement Agreement { get; set; } = new ActionAgreement();
        public string CommittedHash { get; set; } = "";
        public double ArrivalDay { get; set; }
        public List<AgreementStep> Steps { get; set; } = new List<AgreementStep>();
        public List<ActionReceipt> Receipts { get; set; } = new List<ActionReceipt>();
        public string RecoveryDetails { get; set; } = "";
        public bool OperatorAuthorized { get; set; }
    }

    public sealed class AgreementStep
    {
        public string ClauseId { get; set; } = "";
        public int Installment { get; set; }
        public int FulfilledInstallments { get; set; }
        public string Snapshot { get; set; } = "";
        public bool Reserved { get; set; }
        public bool Started { get; set; }
        public double StartedDay { get; set; }
        public bool Completed { get; set; }
        public bool Returned { get; set; }
    }

    /// <summary>The adapter could not prove rollback. Freeze custody until explicit recovery; never refund twice.</summary>
    public sealed class AgreementRecoveryException : Exception
    {
        public string Details { get; }
        public AgreementRecoveryException(string message, string details, Exception inner) : base(message, inner) { Details = details; }
    }

    /// <summary>All callbacks run on the owning game thread. Snapshots and receipts are saved with the campaign.</summary>
    public interface IAgreementBackend
    {
        IReadOnlyList<string> Preflight(ActionAgreement agreement);
        string Capture(ActionAgreement agreement, ActionClause clause);
        void Reserve(ActionAgreement agreement, ActionClause clause, string snapshot);
        void Return(ActionAgreement agreement, ActionClause clause, string snapshot, int fulfilledInstallments);
        void Apply(ActionAgreement agreement, ActionClause clause, string snapshot, int installment);
        void ApplyAssetsAtomically(ActionAgreement agreement, IReadOnlyList<AgreementStep> steps);
        bool Observe(ActionAgreement agreement, ActionClause clause, string snapshot, int installment);
        bool ConditionSatisfied(ActionClause clause, double now);
        double DeliveryDays(ActionAgreement agreement);
        void SaveJournal(AgreementJournal journal);
    }

    public static class ReignAgreementEngine
    {
        public static ActionReceipt Commit(AgreementJournal journal, IAgreementBackend backend, double now, bool operatorAuthorized = false)
        {
            var a = journal.Agreement;
            string hash = a.TermsHash();
            if (journal.CommittedHash.Length > 0)
            {
                if (journal.CommittedHash != hash) throw new InvalidOperationException("The operation ID already belongs to different terms.");
                return Receipt(journal, "Existing operation; no resources changed.", now);
            }
            if (a.State != AgreementState.Accepted || (a.Origin == ActionOrigin.Developer && !operatorAuthorized)
                || (!a.HasRequiredConsents && !(operatorAuthorized && AgreementRules.IsOperatorOrigin(a.Origin))))
                throw new InvalidOperationException("The required participants must authorize the exact current terms.");
            var errors = backend.Preflight(a);
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
            // Capture every term before the first mutation, including repeated claims on one resource.
            journal.Steps = a.Clauses.Select(c => new AgreementStep { ClauseId = c.Id, Snapshot = backend.Capture(a, c) }).ToList();
            journal.CommittedHash = hash;
            journal.OperatorAuthorized = operatorAuthorized && AgreementRules.IsOperatorOrigin(a.Origin);
            journal.ArrivalDay = now + Math.Max(0, backend.DeliveryDays(a));
            a.State = AgreementState.Reserved;
            backend.SaveJournal(journal);
            try
            {
                foreach (var step in journal.Steps)
                {
                    backend.Reserve(a, Clause(journal, step), step.Snapshot);
                    step.Reserved = true;
                    backend.SaveJournal(journal);
                }
                a.State = journal.ArrivalDay > now ? AgreementState.InTransit : AgreementState.Waiting;
                backend.SaveJournal(journal);
            }
            catch (Exception ex)
            {
                Fail(journal, backend, ex);
                throw;
            }
            return Advance(journal, backend, now);
        }

        public static ActionReceipt Advance(AgreementJournal journal, IAgreementBackend backend, double now)
        {
            var a = journal.Agreement;
            if (a.State != AgreementState.InTransit && a.State != AgreementState.Waiting) return Receipt(journal, a.Failure, now);
            if (journal.CommittedHash != a.TermsHash()) throw new InvalidOperationException("Saved agreement terms have changed after commitment.");
            if (now < journal.ArrivalDay && !a.AdvancePayment) return Receipt(journal, "Delivery is in transit.", now);
            try
            {
                // Observe all started effects before considering dependent payment. Re-entry only observes;
                // it never repeats a native action whose adapter already began execution.
                foreach (var step in journal.Steps.Where(s => s.Started && !s.Completed))
                    if (backend.Observe(a, Clause(journal, step), step.Snapshot, step.Installment)) Complete(step);
                // Services are started/observed before considering any delivery payment.
                var ordered = journal.Steps.OrderBy(s => IsAsset(Clause(journal, s)) ? 1 : 0).ToList();
                var readyAssets = new List<AgreementStep>();
                foreach (var step in ordered.Where(s => !s.Completed))
                {
                    var c = Clause(journal, step);
                    if (step.Started) continue;
                    if (now < journal.ArrivalDay && !(a.AdvancePayment && c.ActionId == "give.gold")) continue;
                    if (!Ready(c, step, backend, now)) continue;
                    if (IsAsset(c))
                    {
                        readyAssets.Add(step); continue;
                    }
                    // Backend.Apply must provide idempotency for its operation+clause+installment identity.
                    backend.Apply(a, c, step.Snapshot, step.Installment);
                    step.Started = true;
                    step.StartedDay = now;
                    if (backend.Observe(a, c, step.Snapshot, step.Installment)) Complete(step);
                    backend.SaveJournal(journal);
                }
                if (!a.AdvancePayment)
                {
                    // One reciprocal exchange settles as one batch. An unmet condition on either
                    // side must not allow the other side's assets or payment to leave custody.
                    var outstanding = journal.Steps.Where(s => !s.Completed).ToList();
                    if (outstanding.Any(s => !IsAsset(Clause(journal, s))) || outstanding.Any(s => IsAsset(Clause(journal, s)) && !readyAssets.Contains(s))) readyAssets.Clear();
                }
                if (readyAssets.Count > 0)
                {
                    backend.ApplyAssetsAtomically(a, readyAssets);
                    foreach (var step in readyAssets) { step.Started = true; step.StartedDay = now; Complete(step); }
                    backend.SaveJournal(journal);
                }
                foreach (var step in journal.Steps.Where(s => s.Completed && s.Installment + 1 < Clause(journal, s).Installments))
                {
                    step.Installment++; step.Started = false; step.Completed = false;
                }
                a.State = journal.Steps.All(s => s.Completed) ? AgreementState.Completed : now < journal.ArrivalDay ? AgreementState.InTransit : AgreementState.Waiting;
                backend.SaveJournal(journal);
                return Receipt(journal, a.State == AgreementState.Completed ? "All agreed effects were verified." : "Awaiting agreed delivery or fulfillment.", now);
            }
            catch (Exception ex)
            {
                Fail(journal, backend, ex);
                return Receipt(journal, a.Failure, now);
            }
        }

        public static ActionReceipt Cancel(AgreementJournal journal, IAgreementBackend backend, double now)
        {
            if (journal.Agreement.State != AgreementState.Waiting && journal.Agreement.State != AgreementState.InTransit) throw new InvalidOperationException("Only an unfulfilled active agreement can be cancelled.");
            if (journal.Steps.Any(s => s.Started || s.FulfilledInstallments > 0)) throw new InvalidOperationException("Fulfillment has begun; this agreement cannot be cancelled unilaterally.");
            ReturnUnfulfilled(journal, backend, now);
            if (journal.Agreement.State != AgreementState.RecoveryRequired) journal.Agreement.State = AgreementState.Cancelled;
            backend.SaveJournal(journal);
            return Receipt(journal, "Agreement cancelled; reserved assets returned.", now);
        }

        public static ActionReceipt CancelObservedOrder(AgreementJournal journal, AgreementJournal cancellation,
            string clauseId, string orderId, IAgreementBackend backend, double now)
        {
            var a = journal.Agreement;
            var accepted = cancellation?.Agreement;
            var step = journal.Steps.SingleOrDefault(s => s.ClauseId == clauseId);
            var clause = a.Clauses.SingleOrDefault(c => c.Id == clauseId);
            bool targetsOrder = accepted != null && accepted.Clauses.Any(c =>
                (c.ActionId == "cancel_campaign_order" || c.ActionId == "respond_to_order_report"
                    && c.Arguments.TryGetValue("terms.response", out var response) && response == "cancel")
                && c.Arguments.TryGetValue("terms.orderId", out var target) && target == orderId
                && clause != null && c.ActorId == clause.ActorId && c.RecipientId == clause.RecipientId);
            if (cancellation == null || accepted == null || string.IsNullOrWhiteSpace(orderId) || !targetsOrder
                || cancellation.CommittedHash != accepted.TermsHash()
                || !(accepted.HasBothConsents || cancellation.OperatorAuthorized && accepted.Origin == ActionOrigin.Developer)
                || accepted.State != AgreementState.Completed || cancellation.Steps.Count != accepted.Clauses.Count
                || cancellation.Steps.Count == 0
                || accepted.Clauses.Any(c => cancellation.Steps.Count(s => s.ClauseId == c.Id) != 1)
                || cancellation.Steps.Any(s => !s.Reserved || !s.Started || !s.Completed || s.Returned || s.FulfilledInstallments <= 0)
                || accepted.PlayerId != a.PlayerId || accepted.NpcId != a.NpcId
                || journal.CommittedHash != a.TermsHash()
                || !(a.HasRequiredConsents || journal.OperatorAuthorized && AgreementRules.IsOperatorOrigin(a.Origin))
                || step == null || clause == null || IsAsset(clause) || !step.Reserved || !step.Started || step.Completed || step.Returned)
                throw new InvalidOperationException("Cancellation requires the exact observed order and completed mutual consent.");
            if (a.State == AgreementState.Cancelled) return Receipt(journal, "Existing mutual cancellation; no resources changed.", now);
            if (a.State != AgreementState.Waiting && a.State != AgreementState.InTransit)
                throw new InvalidOperationException("Only an active agreement can be ended by an observed order cancellation.");
            // A stopped order is not fulfillment. Preserve delivered payments and start
            // history; other irreversible work remains explicitly in recovery.
            bool recovery = journal.Steps.Any(s => s != step && s.Started && !s.Completed
                && !IsAsset(Clause(journal, s)));
            foreach (var pending in journal.Steps.Where(s => s.Reserved && !s.Returned
                && IsAsset(Clause(journal, s))).Reverse())
            {
                try { backend.Return(a, Clause(journal, pending), pending.Snapshot, pending.FulfilledInstallments); pending.Returned = true; }
                catch (Exception ex)
                {
                    recovery = true; a.Failure += " Return pending: " + ex.Message;
                    if (ex is AgreementRecoveryException uncertain) journal.RecoveryDetails += uncertain.Details + "\n";
                }
            }
            a.State = recovery ? AgreementState.RecoveryRequired : AgreementState.Cancelled;
            if (recovery && a.Failure.Length == 0) a.Failure = "Other started services require explicit recovery after this order's cancellation.";
            backend.SaveJournal(journal);
            return Receipt(journal, "Order cancelled by agreement " + accepted.Id
                + "; delivered effects retained and unused reservations returned.", now);
        }

        public static bool RetireObservedMeeting(AgreementJournal original, AgreementJournal control,
            string meetingId, int meetingRevision, bool nativeAccepted, IAgreementBackend backend, double now)
        {
            if (!nativeAccepted || original == null || control == null || original == control || string.IsNullOrEmpty(meetingId)
                || original.Agreement.Clauses.Count != 1 || control.Agreement.Clauses.Count != 1
                || original.Steps.Count != 1 || control.Steps.Count != 1) return false;
            var a = original.Agreement; var b = control.Agreement; var term = b.Clauses[0];
            var first = a.Clauses[0]; var before = original.Steps[0]; var after = control.Steps[0];
            if ((first.ActionId != "npc_life.summon_meeting" && first.ActionId != "npc_life.change_meeting")
                || (term.ActionId != "npc_life.change_meeting" && term.ActionId != "npc_life.cancel_meeting")
                || !term.Arguments.TryGetValue("meetingId", out var id) || id != meetingId
                || !term.Arguments.TryGetValue("meetingRevision", out var revision)
                || revision != meetingRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || a.PlayerId != b.PlayerId || a.NpcId != b.NpcId || first.ActorId != term.ActorId || first.RecipientId != term.RecipientId
                || !(a.HasRequiredConsents || original.OperatorAuthorized && a.Origin == ActionOrigin.Developer)
                || !(b.HasRequiredConsents || control.OperatorAuthorized && b.Origin == ActionOrigin.Developer)
                || original.CommittedHash != a.TermsHash() || control.CommittedHash != b.TermsHash()
                || before.ClauseId != first.Id || after.ClauseId != term.Id || !before.Reserved || !before.Started || before.Completed || before.Returned
                || !after.Reserved || !after.Started || after.Returned
                || (b.State != AgreementState.Waiting && b.State != AgreementState.Completed)
                || (a.State != AgreementState.Waiting && a.State != AgreementState.InTransit)) return false;
            a.State = AgreementState.Cancelled;
            Receipt(original, "Meeting commitment superseded by accepted agreement " + b.Id + "; the original stay was not fulfilled.", now);
            backend.SaveJournal(original); return true;
        }

        private static void ReturnUnfulfilled(AgreementJournal journal, IAgreementBackend backend, double now)
        {
            bool recovery = journal.Steps.Any(s => s.Started || s.FulfilledInstallments > 0);
            foreach (var step in journal.Steps.Where(s => s.Reserved && !s.Returned && (!s.Started || IsAsset(Clause(journal, s)))).Reverse())
            {
                try { backend.Return(journal.Agreement, Clause(journal, step), step.Snapshot, step.FulfilledInstallments); step.Returned = true; }
                catch (Exception ex)
                {
                    recovery = true; journal.Agreement.Failure += " Return pending: " + ex.Message;
                    if (ex is AgreementRecoveryException uncertain) journal.RecoveryDetails += uncertain.Details + "\n";
                }
            }
            journal.Agreement.State = recovery ? AgreementState.RecoveryRequired : AgreementState.Impossible;
            backend.SaveJournal(journal);
        }

        private static void Fail(AgreementJournal journal, IAgreementBackend backend, Exception error)
        {
            journal.Agreement.Failure = error.Message;
            if (error is AgreementRecoveryException uncertain)
            {
                journal.RecoveryDetails = uncertain.Details;
                journal.Agreement.State = AgreementState.RecoveryRequired;
                backend.SaveJournal(journal);
            }
            else ReturnUnfulfilled(journal, backend, 0);
        }
        private static bool IsAsset(ActionClause c) => c.ActionId.StartsWith("give.", StringComparison.Ordinal);
        private static bool Ready(ActionClause c, AgreementStep s, IAgreementBackend b, double now) => now >= c.DueDay + s.Installment * c.IntervalDays && b.ConditionSatisfied(c, now);
        private static void Complete(AgreementStep s) { s.Completed = true; s.FulfilledInstallments = Math.Max(s.FulfilledInstallments, s.Installment + 1); }

        private static ActionClause Clause(AgreementJournal journal, AgreementStep step) => journal.Agreement.Clauses.Single(x => x.Id == step.ClauseId);
        public static ActionReceipt Describe(AgreementJournal journal, string message, double now)
        {
            if (journal?.Agreement == null)
                return new ActionReceipt { State = AgreementState.RecoveryRequired, Message = "The saved agreement is unavailable; inspection is required.", Day = now };
            var steps = (journal.Steps ?? new List<AgreementStep>()).Where(s => s != null).ToList();
            var receipt = new ActionReceipt { OperationId = journal.Agreement.Id, TermsHash = journal.CommittedHash,
                State = journal.Agreement.State, Day = now, Message = message,
                ArrivalDay = journal.ArrivalDay,
                Clauses = steps.Select(step => {
                    var matches = (journal.Agreement.Clauses ?? new List<ActionClause>()).Where(c => c != null && c.Id == step.ClauseId).ToList();
                    if (matches.Count != 1) return new ActionClauseReceipt { ClauseId = step.ClauseId, Status = "recovery_required",
                        Reserved = step.Reserved && !step.Returned && !step.Completed, Started = step.Started, FulfilledInstallments = step.FulfilledInstallments };
                    var clause = matches[0];
                    bool terminal = journal.Agreement.State != AgreementState.Waiting && journal.Agreement.State != AgreementState.InTransit
                        && journal.Agreement.State != AgreementState.Reserved;
                    return new ActionClauseReceipt { ClauseId = step.ClauseId, ActionId = clause.ActionId,
                        Status = step.Completed ? "completed" : step.Returned ? "returned" : step.Started ? "executing"
                            : terminal ? journal.Agreement.State.ToString() : now < journal.ArrivalDay ? "in_transit" : "waiting",
                        DueDay = !string.IsNullOrEmpty(clause.ConditionKind) && clause.ConditionKind != "day" ? (double?)null
                            : Math.Max(journal.ArrivalDay, clause.DueDay + step.Installment * clause.IntervalDays), ConditionKind = clause.ConditionKind,
                        Reserved = step.Reserved && !step.Returned && !step.Completed, Started = step.Started,
                        FulfilledInstallments = step.FulfilledInstallments };
                }).ToList(),
                ObservedEffects = steps.Where(x => x.Completed).Select(x => x.ClauseId).ToList() };
            if (receipt.Clauses.Any(c => c.Status == "recovery_required"))
            {
                receipt.State = AgreementState.RecoveryRequired;
                receipt.ObservedEffects.RemoveAll(id => receipt.Clauses.Any(c => c.ClauseId == id && c.Status == "recovery_required"));
                receipt.Message = "The saved journal contains an unmatched clause; inspection is required. Stored agreement state: " + journal.Agreement.State + ".";
            }
            else if (receipt.State == AgreementState.InTransit && journal.ArrivalDay > now)
                receipt.Message = "Agreement accepted; delivery is in transit. "
                    + (journal.ArrivalDay - now).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                    + " campaign days remain. Completed effects: " + steps.Count(s => s.Completed) + "/" + steps.Count + ".";
            return receipt;
        }
        private static ActionReceipt Receipt(AgreementJournal journal, string message, double now)
        {
            var receipt = Describe(journal, message, now);
            // Journal history records transitions, not a changing countdown on
            // every hourly observation. The display view is computed separately.
            receipt.Message = message;
            string Progress(ActionReceipt r) => string.Join("|", (r.Clauses ?? new List<ActionClauseReceipt>())
                .Select(c => c.ClauseId + ":" + c.Status + ":" + c.FulfilledInstallments));
            if (journal.Receipts.Count == 0 || journal.Receipts.Last().State != receipt.State || journal.Receipts.Last().Message != message
                || Progress(journal.Receipts.Last()) != Progress(receipt))
                journal.Receipts.Add(receipt);
            return Describe(journal, message, now);
        }
    }
}
