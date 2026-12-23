using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace WarcryBot
{
    // Sets up the positions MatchLog saved, so a turn from a played match can be tried again.
    // Needs a match running for the board and the units' stats: template is BotSnapshot.Capture().
    public static class BotPositions
    {
        private static readonly Regex Header = new Regex(@"^BOARD turn=(\d+) player=(\d) canMove=(-?\d+) canAttack=(\d) externalUsed=(\d)");
        private static readonly Regex Unit = new Regex(@"^P(\d) - (.+?) tile=(-?\d+)\(.*\) hp=(-?\d+)/\d+ cooldowns=(\d+),(\d+),(\d+) buffs\[(.*?)\] debuffs\[(.*?)\] fresh=(\d+)");

        public static List<BotGameState> Load(string path, BotGameState template)
        {
            List<BotGameState> states = new List<BotGameState>();
            foreach (string line in File.ReadAllLines(path))
            {
                if (line.StartsWith("BOARD turn=")) { states.Add(Read(line, template)); }
            }
            return states;
        }

        public static BotGameState Read(string line, BotGameState template)
        {
            string[] parts = line.Split(new[] { " | " }, StringSplitOptions.None);
            Match header = Header.Match(parts[0]);
            if (!header.Success) { throw new FormatException("Not a board line: " + line); }

            BotGameState state = new BotGameState
            {
                Board = template.Board,
                RockTemplate = template.RockTemplate,
                TurnNumber = int.Parse(header.Groups[1].Value),
                Turn = int.Parse(header.Groups[2].Value),
                MovementTurns = int.Parse(header.Groups[3].Value),
                CanAttack = header.Groups[4].Value == "1",
                ExternalUsed = header.Groups[5].Value == "1"
            };

            for (int i = 1; i < parts.Length; i++)
            {
                Match unit = Unit.Match(parts[i]);
                if (!unit.Success) { throw new FormatException("Can't read the unit: " + parts[i]); }
                string owner = unit.Groups[1].Value, name = unit.Groups[2].Value;

                BotFigure figure;
                if (name == "Rock_Spawnable")
                {
                    figure = template.RockTemplate.Clone();
                    figure.ObjectName = $"Player {owner} - Rock_Spawnable(Clone)";
                }
                else
                {
                    int space = name.LastIndexOf(' ');
                    string kind = name.Substring(0, space);
                    BotFigure model = template.Figures.Find(f => f.ObjectName.Contains(" - " + kind + "_Figurine"));
                    if (model == null) { throw new FormatException(kind + " isn't on either team of the match that's running"); }
                    figure = model.Clone();
                    figure.ObjectName = $"Player {owner} - {kind}_Figurine(Clone){name.Substring(space)}";
                    figure.TeamUnit = true;
                }

                figure.Index = state.Figures.Count;
                figure.Owner = int.Parse(owner);
                figure.Tile = int.Parse(unit.Groups[3].Value);
                figure.Hp = int.Parse(unit.Groups[4].Value);
                figure.Removed = false;
                figure.Defeated = false;
                figure.Incoming = new BotIncoming();
                for (int slot = 0; slot < 3; slot++) { figure.SetCooldown(slot, int.Parse(unit.Groups[5 + slot].Value)); }
                figure.Buffs = ReadEffects(unit.Groups[8].Value);
                figure.Debuffs = ReadEffects(unit.Groups[9].Value);
                figure.FreshEffects = int.Parse(unit.Groups[10].Value);
                state.Figures.Add(figure);
            }
            return state;
        }

        private static StatusDict ReadEffects(string text)
        {
            StatusDict effects = new StatusDict();
            foreach (string entry in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] pair = entry.Split(':');
                effects.Add((int)Enum.Parse(typeof(FigurineEffect.StatusEffects), pair[0]), int.Parse(pair[1]));
            }
            return effects;
        }
    }
}
