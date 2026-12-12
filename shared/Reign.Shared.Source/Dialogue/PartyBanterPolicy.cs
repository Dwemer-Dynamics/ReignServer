using System;
using System.Globalization;

namespace Reign.Shared.Dialogue
{
    // Pure rules shared by the native real-time scheduler and the isolated harness.
    public static class PartyBanterPolicy
    {
        public const int DefaultResponses = 6, DefaultCharacters = 360;
        public const double CooldownDays = 8d / 24d;
        // Status can only reveal new drafts while generation is in progress.
        // Re-evaluate readability every frame so opening the panel wakes a
        // waiting reader immediately. Delivery itself has its own reading clock.
        public static double PollSeconds(bool active, bool generationDone, bool readable,
            bool waitingForDraft, bool traveling)
        {
            if (!active) return traveling ? 5 : 60;
            if (generationDone || !readable) return 30; // settings and recovery
            return waitingForDraft ? .5 : 5;
        }

        public static bool CanStart(bool enabled, bool traveling, bool active, bool chatOpen,
            int eligibleCount, double worldDay, double endedDay, double realSeconds, double retryAfter) =>
            enabled && traveling && !active && !chatOpen && eligibleCount >= 2
            && realSeconds >= retryAfter && (endedDay < 0 || worldDay >= endedDay + CooldownDays);
        public static double ReadingSeconds(string text) => Math.Max(2, Math.Min(6,
            2 + (text ?? "").Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length / 5d));
        // Polling the same failed episode must not keep moving the retry deadline.
        public static double FailureRetryAfter(string previousSession, string previousState,
            string session, string state, double realSeconds, double retryAfter) =>
            state == "failed" && (previousSession != session || previousState != "failed")
                ? Math.Max(retryAfter, realSeconds + 60) : retryAfter;
        public static int CharacterCount(string text) => StringInfo.ParseCombiningCharacters(text ?? "").Length;
        public static bool Fits(string text, int maximum) => !string.IsNullOrWhiteSpace(text)
            && CharacterCount(text) <= maximum && (text ?? "").Length <= maximum * 8;
        public static int OutputTokens(int responses, int characters) =>
            (int)Math.Ceiling(responses * (characters / 2.5d + 170)) + 100;
    }
}
