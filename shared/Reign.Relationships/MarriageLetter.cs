using System;
using System.Linq;

namespace Reign.Relationships
{
    // The writer gets a productive but closed language for wishes and questions.
    // Neither a term nor an assertion about another person is a production.
    public static class MarriageLetter
    {
        private static readonly string[] Openings = {
            "I hope", "I would like to think", "I dare to hope", "I sometimes wonder whether",
            "I ask you to consider whether", "I put this thought to you in the hope that"
        };
        private static readonly string[] Subjects = {
            "our two houses might", "those who come after us might", "the folk of both our houses might",
            "our families might", "we might"
        };
        private static readonly string[] Wishes = {
            "come to know one another as kin", "find more than courtesy at each other’s tables",
            "speak plainly with one another by the hearth", "have a door to knock on in a hard winter",
            "learn to settle differences over supper", "find strength in one another without bowing to anyone",
            "grow old arguing over whose hall serves the better ale", "have cause to bless this day",
            "one day count the road between our halls a short one"
        };
        private static readonly string[] Questions = {
            "What good is a grand hall", "What comfort is a full granary", "What use is a long table",
            "What is the worth of a fine estate"
        };
        private static readonly string[] Conditions = {
            "if there is no one to share it with?", "if a kinsman must knock twice at the gate?",
            "if every guest must be weighed against the size of his purse?"
        };
        private static readonly string[] Closings = {
            "I ask only that you give the match a fair hearing.", "I would welcome a plain answer.",
            "I leave the question in your hands.", "I would hear your thoughts on the match.",
            "I hope you will weigh what this could mean for both our houses."
        };

        public static string Instructions =>
            "Write a persuasive first-person marriage letter in the sender’s voice. The game supplies the address, " +
            "proposal, deadline and signature. Write only the personal appeal. Return a JSON object with exactly " +
            "three string fields: question (optional rhetorical question, use empty string to omit), wish and closing. " +
            "Compose actual sentences by joining one fragment from each successive group with a single space. " +
            "Copy fragments exactly. Choose imagery, cadence and warmth for this speaker and relationship. " +
            "Never add names, facts, terms or commitments.\nquestion: " + Group(Questions) + " " + Group(Conditions) +
            "\nwish: " + Group(Openings) + " " + Group(Subjects) + " " + Group(Wishes) +
            ". (append one period)\nclosing: " + Group(Closings);

        private static string Group(string[] phrases) => "[" + string.Join(" | ", phrases) + "]";

        public static string Appeal(string question, string wish, string closing)
        {
            if (question == null || wish == null || closing == null || question.Length > 160 || wish.Length > 200
                || !Closings.Contains(closing)
                || question.Length != 0 && !Questions.Any(q => Conditions.Any(c => question == q + " " + c))
                || !Openings.Any(o => Subjects.Any(s => Wishes.Any(w => wish == o + " " + s + " " + w + "."))))
                return "";
            return (question.Length == 0 ? "" : question + " ") + wish + "\n\n" + closing;
        }
    }
}
