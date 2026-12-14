using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static class ConversationRecallStore
    {
        internal static List<Dictionary<string, object>> ActiveWindow(ReignDbConnection connection, string session, long first, long last,
            ReignDbTransaction transaction = null)
        {
            var parameters = TestDict("session", session, "first", first, "last", last);
            return ReignDatabase.QuerySql(connection, @"SELECT * FROM conversation_turns WHERE session_id=$session AND status='active'
AND turn_order BETWEEN $first AND $last ORDER BY turn_order;", parameters, transaction);
        }

        internal static List<Dictionary<string, object>> ActiveExchange(ReignDbConnection connection, string session, string exchange,
            ReignDbTransaction transaction = null)
        {
            var parameters = TestDict("session", session, "exchange", exchange);
            return ReignDatabase.QuerySql(connection, "SELECT * FROM conversation_turns WHERE session_id=$session AND exchange_id=$exchange AND status='active' ORDER BY turn_order;", parameters, transaction);
        }

        // Read actual neighbors before observer filtering. A gap in turn numbers can
        // put the preceding speaker outside the ordinary two-turn question window.
        private static List<Dictionary<string, object>> SelectRecallNeighbors(ReignDbConnection connection, string windows)
        {
            return ReignDatabase.QuerySql(connection, @"SELECT DISTINCT ON (t.session_id,t.turn_order,t.turn_id) t.*
FROM jsonb_to_recordset(CAST($windows AS jsonb)) AS w(session_id text, first_turn bigint, last_turn bigint)
CROSS JOIN LATERAL (
    SELECT * FROM conversation_turns
    WHERE session_id=w.session_id AND status='active'
      AND turn_order BETWEEN GREATEST(0,w.first_turn-2) AND w.last_turn+4
    UNION ALL
    (SELECT * FROM conversation_turns
     WHERE session_id=w.session_id AND status='active' AND turn_order<w.first_turn
     ORDER BY turn_order DESC LIMIT 1)
) t ORDER BY t.session_id,t.turn_order,t.turn_id;",
                new Dictionary<string, object> { ["windows"] = windows });
        }

        private static List<Dictionary<string, object>> SelectActiveExchangeTurns(ReignDbConnection connection, string keysJson)
        {
            return ReignDatabase.QuerySql(connection, @"SELECT t.* FROM conversation_turns t
JOIN jsonb_to_recordset(CAST($keys AS jsonb)) AS k(session_id text, exchange_id text)
  ON t.session_id=k.session_id AND t.exchange_id=k.exchange_id
WHERE t.status='active' ORDER BY t.session_id,t.exchange_id,t.turn_order;",
                new Dictionary<string, object> { ["keys"] = keysJson });
        }


        // A batch lives for one observer query. Raw turns still require per-observer filtering.
        internal sealed record Batch(
            ILookup<(string, string), Dictionary<string, object>> Exchanges,
            ILookup<string, Dictionary<string, object>> Neighbors,
            HashSet<(string, string)> Windows)
        {
            internal IEnumerable<Dictionary<string, object>> NeighborsFor(Dictionary<string, object> row)
            {
                string session = ReadString(row, "session_id", "");
                return Neighbors != null && Windows.Contains((session, ReadString(row, "exchange_id", "")))
                    ? Neighbors[session] : null;
            }
        }

        internal static Batch Load(ReignDbConnection connection, IEnumerable<Dictionary<string, object>> anchors,
            bool compactAdjacentContext)
        {
            // Batch only the bounded candidate set. Visibility and projection still run per observer.
            var keys = anchors.Select(r => (Session: ReadString(r, "session_id", ""), Exchange: ReadString(r, "exchange_id", "")))
                .Where(k => k.Exchange.Length > 0).Distinct().ToList();
            var exchanges = keys.Count < 2 ? null : SelectActiveExchangeTurns(connection,
                Json.Serialize(keys.Select(k => TestDict("session_id", k.Session, "exchange_id", k.Exchange)).ToList()))
                .ToLookup(r => (ReadString(r, "session_id", ""), ReadString(r, "exchange_id", "")));
            // Keep the batch local to this observer and request. Sparse exchanges
            // use the original queries so a distant turn cannot inflate the read.
            ILookup<string, Dictionary<string, object>> neighbors = null;
            var windows = exchanges == null || !compactAdjacentContext ? null : exchanges.Select(group => new
            {
                group.Key,
                Start = group.Min(turn => ReadLong(turn, "turn_order", 0)),
                End = group.Max(turn => ReadLong(turn, "turn_order", 0))
            }).Where(window => window.Start >= 0 && window.End - window.Start <= 64).ToList();
            if (windows != null && windows.Count > 1)
                neighbors = SelectRecallNeighbors(connection, Json.Serialize(windows.Select(window =>
                    TestDict("session_id", window.Key.Item1, "first_turn", window.Start, "last_turn", window.End)).ToList()))
                    .ToLookup(turn => ReadString(turn, "session_id", ""), StringComparer.Ordinal);
            return new Batch(exchanges, neighbors, neighbors == null ? null : windows.Select(w => w.Key).ToHashSet());
        }
    }
}
