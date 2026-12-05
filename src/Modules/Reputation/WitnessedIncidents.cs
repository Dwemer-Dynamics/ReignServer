using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        internal sealed record WitnessedFact(string Campaign, string Timeline, double Day, string Kind, string Key,
            string Receipt, string Hash, string Conduct, string Subject, string SecondSubject, string Author,
            string Summary, int Base, double Seriousness, string Evidence = "firsthand", string Realm = "", string Clan = "",
            string SecondClan = "", string Addressee = "", WitnessNewsOrigin News = null);
        internal sealed record WitnessNewsOrigin(string Kind, string Event, string Settlement, string Realm, string Clan,
            string[] Realms, double? X = null, double? Y = null, int? Own = null, int? Opposition = null,
            string Odds = "", bool Seed = true, string SharedSummary = "", OfficeReportTerms OfficeReport = null);
        internal sealed record OfficeReportTerms(string Governor, string ClanLeader, string RepeatKey);
        internal const string CommercialOfficialRoute = "commercial_official";
        internal const string LocalSecurityOfficialRoute = "local_security_official";
        internal sealed record WitnessContact(string Hero, string Audience, bool Local, double TravelDays, string Realm = "");
        internal sealed record WitnessStake(string Subject, double Weight, double Temperament, int? Basis = null, int Personal = 0);
        internal sealed record WitnessExposure(string Hero, string Route, double Bond, double Loyalty, double Temperament,
            IReadOnlyList<WitnessStake> Stakes, IReadOnlyList<WitnessContact> Contacts);

        internal static double WitnessInclination(Dictionary<string, object> traits)
        {
            double Trait(string key) => RelationshipsService.RelationshipTraitPercent(traits, key) / 100d;
            return .30 * Trait("sociability") + .25 * Trait("curiosity") + .20 * Trait("impulsiveness")
                + .15 * Trait("pride") + .10 * (1 - Trait("tact"));
        }

        internal static double ProtectiveSilenceChance(double bond, double loyalty, double seriousness)
        {
            if (bond < 60 || loyalty < .70) return 0;
            return Math.Clamp(.35 + .63 * ((bond - 60) / 40 + (loyalty - .70) / .30) / 2
                - .10 * seriousness, 0, .98);
        }

        internal static int WitnessedChange(int baseline, double evidence, double stake, double temperament) =>
            (int)Math.Round(baseline * evidence * stake * temperament, MidpointRounding.AwayFromZero);

        private static long ExistingWitnessNumber(WitnessedFact fact, Dictionary<string, object> existing)
        {
            // A decided side has exactly one result per commander and role, including concurrent retries.
            if (fact.Kind == "native_outcome" && fact.Key.StartsWith("combat_v2_", StringComparison.Ordinal)
                && (ReadString(existing, "subject_id", "") != fact.Subject || ReadString(existing, "conduct", "") != fact.Conduct))
                return 0;
            return Convert.ToInt64(existing["incident_no"]);
        }

        // The caller owns the accepted gameplay transaction and its restore fence.
        internal static long RecordWitnessedFact(ReignDbConnection c, WitnessedFact fact, IReadOnlyList<WitnessExposure> audience)
        {
            var p = new Dictionary<string, object> {
                ["timeline"] = fact.Timeline, ["time"] = fact.Day, ["sourceKind"] = fact.Kind, ["sourceKey"] = fact.Key,
                ["receipt"] = fact.Receipt, ["hash"] = fact.Hash, ["subject"] = fact.Subject, ["second"] = fact.SecondSubject,
                ["author"] = fact.Author, ["conduct"] = fact.Conduct, ["evidence"] = fact.Evidence, ["summary"] = fact.Summary,
                ["base"] = fact.Base, ["seriousness"] = fact.Seriousness, ["version"] = 1, ["reason"] = "accepted_source" };
            var existing = ReputationStore.FindWitnessSource(c, p);
            if (existing != null) return ExistingWitnessNumber(fact, existing);
            p["seq"] = ReputationStore.NextWitnessSequence(c, p);
            // A simultaneous native and conversation adapter can have waited on the same stream head.
            existing = ReputationStore.FindWitnessSource(c, p);
            if (existing != null) return ExistingWitnessNumber(fact, existing);
            long incident = ReputationStore.InsertWitnessIncident(c, p);
            p["incident"] = incident;
            p["realm"] = fact.Realm; p["clan"] = fact.Clan;
            p["secondClan"] = fact.SecondClan;
            p["policy"] = RelationshipsService.WitnessOpinionsActive(c,fact.Campaign,fact.Timeline) ? 1 : 0;
            ReputationStore.StampWitnessLocation(c,p);
            ReputationStore.InsertWitnessVersion(c, p);
            if (fact.News != null || fact.Addressee.Length != 0) ReputationStore.StoreWitnessOrigin(c, p, fact.News, fact.Addressee);
            if (fact.News?.OfficeReport != null) QueueOfficeReports(c, p, fact);
            var visitTerms=fact.Conduct=="repeated_house_visit" && fact.Kind=="native_outcome" && fact.Evidence=="firsthand"
                ? DialogueService.PrivateVisitVowHolders(c,fact.Timeline,fact.Subject,fact.Day) : null;
            if (visitTerms?.Count>0) ReputationStore.RecordVisitObligations(c,incident,visitTerms);
            RecordWitnessTelling(c,fact,audience,p,visitTerms);
            return incident;
        }

        private static void QueueOfficeReports(ReignDbConnection c, Dictionary<string, object> context, WitnessedFact fact)
        {
            var terms = fact.News.OfficeReport;
            // Office notices use the same saved delivery queue and restore boundary as other witness reports.
            var mail = new Dictionary<string, object>(context) {
                ["sender"] = "", ["audience"] = fact.News.Kind == Reign.Core.Contracts.Relationships.ReignWitnessOutcomeRules.LocalSecurityKind
                    ? LocalSecurityOfficialRoute : CommercialOfficialRoute,
                ["recipientRealm"] = fact.News.Realm, ["groupScope"] = fact.News.Clan, ["due"] = OfficeNewsDue(fact.News, fact.Day)
            };
            foreach (string official in new[] { terms.Governor, terms.ClanLeader }.Distinct(StringComparer.Ordinal))
            {
                if (official.Length == 0 || official == fact.Subject) continue;
                mail["recipient"] = official;
                ReputationStore.EnqueueWitnessContact(c, mail);
            }
        }

        internal static double OfficeNewsDue(WitnessNewsOrigin news, double day)
        {
            string salt = news.Kind == Reign.Core.Contracts.Relationships.ReignWitnessOutcomeRules.LocalSecurityKind
                ? "|local_security_notice" : "|commercial_notice";
            return day + (1d + 2d * DeterministicSocialRoll(news.Event + salt)) / 24d;
        }

        internal static long CorrectCourtFinding(ReignDbConnection c,WitnessedFact correction,string originalKey,IReadOnlyList<WitnessExposure> audience)
        {
            var p = new Dictionary<string,object> { ["timeline"]=correction.Timeline,["sourceKey"]=originalKey,
                ["subject"]=correction.Subject,["receipt"]=correction.Key,["time"]=correction.Day };
            var source = ReputationStore.CourtRevisionSource(c,p);
            if (source == null || ReadBool(source,"repeated",false)) return ReadLong(source,"incident_no",0);
            p["seq"] = ReputationStore.NextWitnessSequence(c,p);
            source = ReputationStore.CourtRevisionSource(c,p);
            if (source == null || ReadBool(source,"repeated",false)) return ReadLong(source,"incident_no",0);
            long incident = ReadLong(source,"incident_no",0);
            int baseline = ReadInt(source,"base_delta",0);
            string summary = correction.Summary;
            if (baseline != 0) summary += " The public evidence heard before the ruling remains on record.";
            var updated = correction with { Conduct=ReadString(source,"conduct","public_accusation"),Base=baseline,Summary=summary,Evidence="corrected" };
            p["incident"]=incident; p["version"]=ReadInt(source,"latest",1)+1; p["reason"]="correction"; p["base"]=baseline;
            p["evidence"]="corrected"; p["summary"]=summary; p["policy"]=ReadInt(source,"policy_version",0);
            p["operationDay"]=correction.Day;
            ReputationStore.InsertWitnessVersion(c,p);
            RecordWitnessTelling(c,updated,audience,p);
            return incident;
        }

        // Restoring a reported fact after a stronger telling must preserve the evidence
        // each person actually had before embellishment. An unknown accusation grants no credit.
        internal static int CorrectedWitnessCredit(int originalBase,Dictionary<string,object> first) =>
            originalBase == 0 || first == null ? 0 : ReadInt(first,"version",0)==1 ? ReadInt(first,"desired",0)
            : WitnessedChange(originalBase,ReadDouble(first,"evidence_weight",0),ReadDouble(first,"stake",0),ReadDouble(first,"temperament",1));

        private static void RecordWitnessTelling(ReignDbConnection c,WitnessedFact fact,IReadOnlyList<WitnessExposure> audience,
            Dictionary<string,object> p,Dictionary<string,string> visitTerms=null)
        {
            long incident = Convert.ToInt64(p["incident"]);
            var original = ReadString(p,"reason","") == "correction"
                ? ReputationStore.EarliestWitnessJudgments(c,fact.Timeline,incident,audience.Select(person=>person.Hero)) : null;
            string seed = string.Join("|", "witness.v1", fact.Campaign, fact.Timeline, fact.Kind, fact.Key);
            var knowledge = new List<Dictionary<string, object>>();
            var reactions = new List<Dictionary<string, object>>();
            var candidates = new List<(WitnessExposure Person, double Inclination)>();
            int witnesses = 0;
            foreach (var person in audience)
            {
                bool bystander = person.Route is "witness" or "official_result";
                if (bystander) witnesses++;
                bool harmful = fact.Base < 0 || fact.Conduct == "public_accusation";
                double chance = bystander && harmful ? ProtectiveSilenceChance(person.Bond, person.Loyalty, fact.Seriousness) : 0;
                double roll = DeterministicSocialRoll(seed + "|silence|" + person.Hero);
                bool silent = roll < chance;
                double protective = harmful ? Math.Clamp(person.Bond / 100d, 0, 1) * person.Loyalty : 0;
                double inclination = Math.Clamp(person.Temperament - .20 * protective, 0, 1);
                if (fact.Kind != "accepted_personal_reaction")
                    knowledge.Add(new() { ["observer"] = person.Hero, ["sender"] = fact.Author, ["route"] = person.Route,
                        ["silent"] = silent ? 1 : 0, ["chance"] = chance, ["roll"] = roll, ["inclination"] = inclination });
                if (bystander && !silent && person.Contacts.Count > 0) candidates.Add((person, inclination));
                foreach (var stake in person.Stakes)
                {
                    if (stake.Subject.Equals(person.Hero, StringComparison.OrdinalIgnoreCase)) continue;
                    double evidence = fact.Conduct == "public_accusation" ? 0 : fact.Evidence switch
                    {
                        "authoritative" or "firsthand" => 1, "corroborated" => .75, "credible_report" => .40, _ => 0
                    };
                    int basis = visitTerms?.ContainsKey(person.Hero)==true && stake.Subject==fact.Subject ? -18 : stake.Basis ?? fact.Base;
                    int desired = WitnessedChange(basis, evidence, stake.Weight, stake.Temperament);
                    if (stake.Personal < 0 && stake.Personal < desired) desired = stake.Personal;
                    if (original != null)
                    {
                        original.TryGetValue((person.Hero,stake.Subject),out var first);
                        desired = CorrectedWitnessCredit(fact.Base,first);
                        evidence = ReadDouble(first,"evidence_weight",0);
                    }
                    reactions.Add(new() { ["observer"] = person.Hero, ["subject"] = stake.Subject, ["weight"] = evidence,
                        ["stake"] = stake.Weight, ["temperament"] = stake.Temperament, ["basis"]=basis, ["desired"] = desired, ["prior"] = 0,
                        ["actual"] = 0, ["status"] = desired == 0 ? "zero_change" : "awaiting_cutover" });
                }
            }
            p["knowledge"] = Json.Serialize(knowledge);
            if (knowledge.Count != 0) ReputationStore.InsertWitnessKnowledge(c, p);
            ApplyWitnessReactions(c, fact.Campaign, fact.Timeline, p, reactions);
            int rank = 0;
            bool seeded = false;
            foreach (var candidate in candidates.OrderByDescending(x => x.Inclination)
                .ThenBy(x => x.Person.Hero, StringComparer.Ordinal).Take(3))
            {
                rank++;
                var person = candidate.Person;
                double chance = Math.Min(.95, .05 + .75 * candidate.Inclination + .15 * fact.Seriousness
                    + .10 * Math.Clamp((witnesses - 1) / 49d, 0, 1));
                double roll = DeterministicSocialRoll(seed + "|tell|" + person.Hero);
                bool chosen = !seeded && roll < chance;
                p["observer"] = person.Hero; p["rank"] = rank; p["chance"] = chance; p["roll"] = roll; p["chosen"] = chosen ? 1 : 0;
                ReputationStore.InsertWitnessGossipRoll(c, p);
                if (!chosen) continue;
                var contact = person.Contacts.OrderBy(x => DeterministicSocialRoll(seed + "|contact|" + person.Hero + "|" + x.Hero)).First();
                double delay = DeterministicSocialRoll(seed + "|delay|" + person.Hero + "|" + contact.Hero);
                p["due"] = fact.Day + (contact.Local ? (1 + 2 * delay) / 24 : contact.TravelDays * (.45 + .20 * delay));
                p["sender"] = person.Hero; p["recipient"] = contact.Hero; p["audience"] = contact.Audience;
                p["recipientRealm"] = contact.Realm;
                ReputationStore.EnqueueWitnessContact(c, p);
                seeded = true;
            }
        }
    }
}
