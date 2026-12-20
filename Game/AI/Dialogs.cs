using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;

namespace WindBot.Game.AI
{
    [DataContract]
    public class DialogsData
    {
        [DataMember]
        public string[] welcome { get; set; }
        [DataMember]
        public string[] deckerror { get; set; }
        [DataMember]
        public string[] duelstart { get; set; }
        [DataMember]
        public string[] newturn { get; set; }
        [DataMember]
        public string[] endturn { get; set; }
        [DataMember]
        public string[] directattack { get; set; }
        [DataMember]
        public string[] attack { get; set; }
        [DataMember]
        public string[] ondirectattack { get; set; }
        [DataMember]
        public string facedownmonstername { get; set; }
        [DataMember]
        public string[] activate { get; set; }
        [DataMember]
        public string[] summon { get; set; }
        [DataMember]
        public string[] setmonster { get; set; }
        [DataMember]
        public string[] chaining { get; set; }
        [DataMember]
        public string[] surrender { get; set; }
        [DataMember]
        public string[] custom { get; set; }
        // Bot Theater: lines for the cards and effects a bot activates (see Dialogs.ActivationLines)
        [DataMember]
        public string[] fieldspell { get; set; }
        [DataMember]
        public string[] equipspell { get; set; }
        [DataMember]
        public string[] spelltrap { get; set; }
        [DataMember]
        public string[] response { get; set; }
        [DataMember]
        public string[] countertrap { get; set; }
        [DataMember]
        public string[] monstereffect { get; set; }
        [DataMember]
        public string[] quickeffect { get; set; }
        [DataMember]
        public string[] ritualspell { get; set; }
    }
    public class Dialogs
    {
        private GameClient _game;

        private string[] _welcome;
        private string[] _deckerror;
        private string[] _duelstart;
        private string[] _newturn;
        private string[] _endturn;
        private string[] _directattack;
        private string[] _attack;
        private string[] _ondirectattack;
        private string _facedownmonstername;
        private string[] _activate;
        private string[] _summon;
        private string[] _setmonster;
        private string[] _chaining;
        private string[] _surrender;
        private string[] _custom;
        private string[] _fieldspell;
        private string[] _equipspell;
        private string[] _spelltrap;
        private string[] _response;
        private string[] _countertrap;
        private string[] _monstereffect;
        private string[] _quickeffect;
        private string[] _ritualspell;

        // Bot Theater: what goes in the attack lines. {0} is the attacking monster, {1} the monster
        // attacked (for a direct attack, the player attacked) and {2} the player attacked or the
        // player whose monster is attacked; in our "attacked directly" line, {1} is us and {2}
        // the player who attacked. In two-player and tag duels the game doesn't say who
        // is playing, so these two are set from the room (the opponent now playing, and the
        // player now playing on our side).
        public string OpponentName { get; set; }
        public string OwnName { get; set; }
        // Bot Theater: {3} in a line is the speaker's tag partner (in other duels there's none,
        // so a line without {3} is said instead if there is one), except in the turn lines: in a
        // "newturn" line it's the player who played the turn before, in an "endturn" line the
        // player who plays next.
        public string PartnerName { get; set; }

        // Bot Theater (every mode; it began with the four-player free-for-all, where the game shows
        // what a bot says in a speech bubble from its portrait): the bots only say these: a summon
        // line when they summon a monster, a "welcome" line when they attack directly or an
        // "attack" line when they attack a monster, "newturn" and "endturn" lines when their turn
        // starts and ends, an "attacked directly" line when they're knocked out (or lose a
        // two-player duel), and a "direct attack" line when they win. The game shows the summon,
        // attack and turn lines only if the speaker's place on the screen is free (no line showing
        // there): they're sent marked with SkippableMark. The last two are never skipped.
        public bool FourPlayer { get; set; }

        // Bot Theater: the first character of a line the game may skip (taken off before it's shown).
        public const char SkippableMark = '\u0001';

        // An attack we declare. target: the monster attacked (null if it's face-down);
        // targetPlayer: the player attacked, or the one whose monster is attacked.
        public void SendAttackLine(string attacker, string target, string targetPlayer, bool direct)
        {
            if (direct)
                SendFourPlayerLine(_welcome, true, attacker, targetPlayer, targetPlayer);
            else
                SendFourPlayerLine(_attack, true, ShortName(attacker), string.IsNullOrEmpty(target) ? _facedownmonstername : target, targetPlayer);
        }

        // Bot Theater: in "attack", "directattack", "monstereffect" and "quickeffect" lines, {0}
        // (the monster) is its name without the archetype it starts with ("Reactor Dragon" for
        // "Ancient Gear Reactor Dragon"; see ShortNames and Dialogs/shortnames.txt; a name with
        // "/Assault Mode" is said without it, and isn't shortened any other way), and then only
        // up to the first comma ("Albaz, attack!" for "Albaz, the Ashened"), or, with no comma, up
        // to "the" if that's the first word starting with a small letter ("Maestroke" for
        // "Maestroke the Symphony Djinn", but "Keeper of the Shrine" stays whole). The names below
        // stay whole: cut at "the", they'd read oddly.
        private static readonly HashSet<string> KeepWholeName = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Beyond the Pendulum",
            "Exceed the Pendulum",
            "Confronting the \"C\"",
            "Muckraker From the Underworld",
            "Tour Bus From the Underworld",
            "Tour Guide From the Underworld",
            "Soaring Eagle Above the Searing Land",
            "The Shadow Who Controls the Dark",
        };

        private string ShortName(string name)
        {
            if (string.IsNullOrEmpty(name) || KeepWholeName.Contains(name.Trim()))
                return name;
            string takenOut;
            if (_shortNames.TakeOut(name, out takenOut))
                return takenOut;    // ("/Assault Mode" out: no other shortening)
            name = _shortNames.Skip(name);
            int comma = name.IndexOf(',');
            if (comma > 0)
                return name.Substring(0, comma).TrimEnd();
            string[] words = name.Split(' ');
            for (int i = 0; i < words.Length; ++i)
            {
                if (words[i].Length > 0 && char.IsLower(words[i][0]))
                {
                    if (words[i] == "the" && i > 0)
                        return string.Join(" ", words, 0, i);
                    break;
                }
            }
            return name;
        }

        // We're knocked out; attacker: what attacked us directly (null if not knocked out that way);
        // byPlayer: the player who knocked us out. {1} is us, {2} that player.
        public void SendKnockedOut(string attacker, string self, string byPlayer)
        {
            SendFourPlayerLine(_ondirectattack, false, attacker, self, byPlayer);
        }

        // We've won; lastOpponent: the last player knocked out.
        public void SendVictory(string monster, string lastOpponent)
        {
            SendFourPlayerLine(_directattack, false, ShortName(monster), lastOpponent, lastOpponent);
        }

        // A "newturn" line as our turn starts ({3}: who played the turn before; said only
        // NewTurnChatChance percent of the time) or an "endturn" line as it ends ({3}: who plays
        // next). {1} is us, {2} the opponent our lines name.
        public void SendTurnLine(bool newTurn, string otherPlayer)
        {
            if (newTurn && !ChanceToSay(NewTurnChatChance))
                return;
            SendFourPlayerLine(newTurn ? _newturn : _endturn, true, null, OwnName, OpponentName, otherPlayer ?? "you");
        }

        // A random line from the list, with args in {0}, {1}... If something is missing (no card
        // name, say), a line that doesn't need it if there is one; else the word for a face-down
        // monster in {0} and "you" for the rest. skippable: the game may leave it out.
        private void SendFourPlayerLine(IList<string> array, bool skippable, params string[] args)
        {
            if (!_game._chat || array == null || array.Count == 0)
                return;
            // {3}: our tag partner, unless the line has its own
            if (args.Length < 4)
            {
                string[] all = new string[4];
                Array.Copy(args, all, args.Length);
                all[3] = PartnerName;
                args = all;
            }
            List<string> pool = array.Where(line => HasEverything(line, args)).ToList();
            if (pool.Count == 0)
                pool = array.ToList();
            object[] filled = new object[args.Length];
            for (int i = 0; i < args.Length; ++i)
                filled[i] = !string.IsNullOrEmpty(args[i]) ? args[i] : (i == 0 ? _facedownmonstername : i == 3 ? "my partner" : "you");
            string message = PickLine(pool, filled);
            if (string.IsNullOrEmpty(message))
                return;
            // "on their {1}" with {1} = "their face-down monster": say "their" once
            message = DoubledWord.Replace(message, "$1");
            message = char.ToUpper(message[0]) + message.Substring(1);
            _game.Chat(skippable ? SkippableMark + message : message);
        }

        private static readonly Regex DoubledWord = new Regex(@"\b(their|your|the|my|his|her) \1\b", RegexOptions.IgnoreCase);

        private static readonly Regex Placeholder = new Regex(@"(?<!\{)\{(\d+)");

        // Whether every {n} in the line has something to go in it.
        private static bool HasEverything(string line, string[] args)
        {
            foreach (Match match in Placeholder.Matches(line))
            {
                int index = int.Parse(match.Groups[1].Value);
                if (index >= args.Length || string.IsNullOrEmpty(args[index]))
                    return false;
            }
            return true;
        }

        // A random line from the list with its {0}, {1}... filled in. Lines that can't be filled in
        // (one with a {3} where there's nothing for it, or a stray brace) are skipped instead of
        // stopping the bot with an error.
        private static string PickLine(IList<string> array, object[] opts)
        {
            if (array == null || array.Count == 0)
                return null;
            List<string> usable = new List<string>();
            foreach (string line in array)
            {
                string message = FormatLine(line, opts);
                if (message != null)
                    usable.Add(message);
            }
            if (usable.Count == 0)
                return null;
            return usable[Program.Rand.Next(usable.Count)];
        }

        private static string FormatLine(string line, object[] opts)
        {
            if (line == null)
                return null;
            try
            {
                return string.Format(line, opts);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        public Dialogs(GameClient game)
        {
            _game = game;
            _shortNames = new ShortNames();
            Load(game.Dialog);
        }

        // Bot Theater: the archetype part left out of shortened names (see ShortName).
        private readonly ShortNames _shortNames;

        /// <summary>
        /// Bot Theater (every mode): the lines come from Dialogs/4ffa.json when that file is there
        /// (else from the usual dialog file).
        /// </summary>
        public void UseFourPlayerLines()
        {
            const string fourPlayerFile = "4ffa";
            string path = Path.Combine("Dialogs", fourPlayerFile + ".json");
            if (File.Exists(path))
            {
                // A mistake in the file mustn't stop the bot using the Bot Theater line rules: it
                // keeps the lines it has (the usual dialog file's, and the built-in ones for the
                // lists that have them) and says in its log where the mistake is.
                try
                {
                    Load(fourPlayerFile);
                }
                catch (Exception ex)
                {
                    string where = null;
                    try
                    {
                        where = FindJsonMistake(File.ReadAllText(path));
                    }
                    catch (Exception)
                    {
                    }
                    Logger.WriteErrorLine("Dialogs/" + fourPlayerFile + ".json has a mistake"
                        + (where != null ? " on " + where : "") + " (" + ex.Message
                        + "). Using the standard lines until it's fixed.");
                }
            }
            LoadNameRules();
        }

        // ---- Finding a mistake in a JSON file (the reader used above doesn't say where it is) ----
        private class JsonMistake : Exception
        {
            public readonly int Position;
            public JsonMistake(int position)
            {
                Position = position;
            }
        }

        // Where the first mistake in the text is, as "line L, column C: <the line>", or null if
        // none is found.
        private static string FindJsonMistake(string text)
        {
            int i = 0;
            int at;
            try
            {
                JsonValue(text, ref i);
                JsonSpace(text, ref i);
                if (i >= text.Length)
                    return null;
                at = i;
            }
            catch (JsonMistake mistake)
            {
                at = Math.Min(mistake.Position, text.Length);
            }
            int lineStart = text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
            if (at == 0)
                lineStart = 0;
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
                lineEnd = text.Length;
            int line = 1;
            for (int k = 0; k < lineStart; ++k)
                if (text[k] == '\n')
                    ++line;
            return "line " + line + ", column " + (at - lineStart + 1) + ": " + text.Substring(lineStart, lineEnd - lineStart).Trim();
        }

        private static void JsonSpace(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                ++i;
        }

        private static void JsonExpect(string s, ref int i, char c)
        {
            JsonSpace(s, ref i);
            if (i >= s.Length || s[i] != c)
                throw new JsonMistake(i);
            ++i;
        }

        private static void JsonString(string s, ref int i)
        {
            JsonSpace(s, ref i);
            if (i >= s.Length || s[i] != '"')
                throw new JsonMistake(i);
            ++i;
            while (i < s.Length && s[i] != '"')
            {
                if (s[i] == '\n')
                    throw new JsonMistake(i);
                if (s[i] == '\\')
                    ++i;
                ++i;
            }
            if (i >= s.Length)
                throw new JsonMistake(i);
            ++i;
        }

        private static void JsonValue(string s, ref int i)
        {
            JsonSpace(s, ref i);
            if (i >= s.Length)
                throw new JsonMistake(i);
            char c = s[i];
            if (c == '{' || c == '[')
            {
                char close = c == '{' ? '}' : ']';
                ++i;
                JsonSpace(s, ref i);
                if (i < s.Length && s[i] == close)
                {
                    ++i;
                    return;
                }
                while (true)
                {
                    if (c == '{')
                    {
                        JsonString(s, ref i);
                        JsonExpect(s, ref i, ':');
                    }
                    JsonValue(s, ref i);
                    JsonSpace(s, ref i);
                    if (i < s.Length && s[i] == ',')
                    {
                        ++i;
                        continue;
                    }
                    JsonExpect(s, ref i, close);
                    return;
                }
            }
            if (c == '"')
            {
                JsonString(s, ref i);
                return;
            }
            int start = i;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.'))
                ++i;
            string word = s.Substring(start, i - start);
            double number;
            if (word == "true" || word == "false" || word == "null"
                || (word.Length > 0 && double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out number)))
                return;
            throw new JsonMistake(start);
        }

        // ---- Bot Theater: lines for the cards and effects we activate ----
        // Each list can be replaced by a list of the same name in Dialogs/4ffa.json (an empty list
        // turns those lines off); these are used when the file has none. All may be skipped (see
        // FourPlayer). The card names said in them follow Dialogs/exceptions.txt (NameRule).
        // fieldspell: a Field Spell is activated. {0}: "the" and its name in lower case, or for a
        //   name in exceptions.txt, its name as written on the card.
        private static readonly string[] DefaultFieldSpell = { "Welcome to {0}!" };
        // equipspell: a Spell or Trap effect that equips, or a monster effect that equips the
        //   monster itself to another monster (see GameAI, equip lines). {0}: the monster equipped;
        //   {1}: "the" and the equipped card's name in lower case, or for a name in exceptions.txt,
        //   its name in sentence case (only the first letter a capital).
        private static readonly string[] DefaultEquipSpell = { "Take {1}, {0}!" };
        // spelltrap: a Normal or Continuous Spell from the hand, a Quick-Play Spell or a Normal or
        //   Continuous Trap that isn't answering an opponent, or a Pendulum Scale. {0}: its name in
        //   sentence case.
        private static readonly string[] DefaultSpellTrap = { "{0}!" };
        // response: a Quick-Play Spell or a Normal or Continuous Trap answering an opponent's
        //   activation, summon or attack. {0}: its name in sentence case.
        private static readonly string[] DefaultResponse = { "Not so fast!  {0}!", "Too slow!  {0}!" };
        // countertrap: a Counter Trap. {0}: its name in lower case; {1}: in sentence case.
        private static readonly string[] DefaultCounterTrap =
        {
            "Nice try!  It would have worked but for my {0}.",
            "I'm one step ahead of you!  {1}!",
            "I can see right through you, so I prepared my {0}!",
            "Not if my {0} has anything to say about it!",
            "As if!",
            "You're too predictable!  I set my {0} up for just this outcome!",
            "I knew you'd try something like this, so I prepared my {0} to stop you!",
            "I thought you might try this!  Good thing I prepared my {0} just in case!",
        };
        // monstereffect: a monster's effect that isn't a Quick Effect. {0}: the monster.
        private static readonly string[] DefaultMonsterEffect =
        {
            "Show me your technique, {0}!",
            "Use your power, {0}!",
            "Show us your trick, {0}!",
            "Demonstrate your ability, {0}!",
        };
        // quickeffect: a monster's Quick Effect. {0}: the monster.
        private static readonly string[] DefaultQuickEffect =
        {
            "Quickly, {0}, use your ability!",
            "{0}, use your power before it's too late!",
            "{0}, now's your chance to use your technique!",
            "Now, {0}!",
        };
        // ritualspell: a Ritual Spell, said only RitualSpellChatChance percent of the time. {0}: its
        //   name in lower case.
        private static readonly string[] DefaultRitualSpell = { "I fulfill the {0}!" };
        private const int RitualSpellChatChance = 50;
        // A card on the "*" list in exceptions.txt: only its name.
        private static readonly string[] NameOnly = { "{0}!" };

        // Dialogs/exceptions.txt: one card name a line. A name on its own: a Field Spell's name is
        // said as written on the card, an Equip Spell's in sentence case, and neither gets "the".
        // "*" before the name: the line is only the name in sentence case and "!". "/" before the
        // name, then a line in quotes: an Equip Spell says that line ({0}: the monster it targets).
        private class NameRule
        {
            public char Mark;       // ' ', '*' or '/'
            public string Line;     // for '/'
        }
        private readonly Dictionary<string, NameRule> _nameRules = new Dictionary<string, NameRule>(StringComparer.OrdinalIgnoreCase);
        private static readonly Regex QuotedLine = new Regex("^(.+?)\\s+[\"\u201C](.*)[\"\u201D]$");

        private void LoadNameRules()
        {
            _nameRules.Clear();
            string path = Path.Combine("Dialogs", "exceptions.txt");
            if (!File.Exists(path))
                return;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                    continue;
                NameRule rule = new NameRule { Mark = ' ' };
                if (line[0] == '*' || line[0] == '/')
                {
                    rule.Mark = line[0];
                    line = line.Substring(1).Trim();
                }
                if (rule.Mark == '/')
                {
                    Match match = QuotedLine.Match(line);
                    if (!match.Success)
                        continue;
                    line = match.Groups[1].Value.Trim();
                    rule.Line = match.Groups[2].Value;
                }
                if (line.Length > 0)
                    _nameRules[line] = rule;
            }
        }

        private NameRule RuleFor(string name)
        {
            NameRule rule;
            return _nameRules.TryGetValue(name.Trim(), out rule) ? rule : null;
        }

        // The name with only its first letter a capital.
        private static string SentenceCase(string name)
        {
            string lower = name.ToLowerInvariant();
            for (int i = 0; i < lower.Length; ++i)
                if (char.IsLetter(lower[i]))
                    return lower.Substring(0, i) + char.ToUpperInvariant(lower[i]) + lower.Substring(i + 1);
            return lower;
        }

        public void SendFieldSpellLine(string name)
        {
            NameRule rule = RuleFor(name);
            if (rule != null && rule.Mark == '*')
                SendFourPlayerLine(NameOnly, true, SentenceCase(name));
            else
                SendFourPlayerLine(_fieldspell ?? DefaultFieldSpell, true, rule != null ? name : "the " + name.ToLowerInvariant());
        }

        public void SendEquipSpellLine(string name, string target)
        {
            NameRule rule = RuleFor(name);
            if (rule != null && rule.Mark == '*')
                SendFourPlayerLine(NameOnly, true, SentenceCase(name));
            else if (rule != null && rule.Mark == '/')
                SendFourPlayerLine(new[] { rule.Line }, true, target);
            else
                SendFourPlayerLine(_equipspell ?? DefaultEquipSpell, true, target, rule != null ? SentenceCase(name) : "the " + name.ToLowerInvariant());
        }

        // response: it answers an opponent's activation, summon or attack
        public void SendSpellTrapLine(string name, bool response)
        {
            SendFourPlayerLine(response ? _response ?? DefaultResponse : _spelltrap ?? DefaultSpellTrap, true, SentenceCase(name));
        }

        public void SendRitualSpellLine(string name)
        {
            if (ChanceToSay(RitualSpellChatChance))
                SendFourPlayerLine(_ritualspell ?? DefaultRitualSpell, true, name.ToLowerInvariant());
        }

        public void SendCounterTrapLine(string name)
        {
            SendFourPlayerLine(_countertrap ?? DefaultCounterTrap, true, name.ToLowerInvariant(), SentenceCase(name));
        }

        public void SendMonsterEffectLine(string monster, bool quickEffect)
        {
            SendFourPlayerLine(quickEffect ? _quickeffect ?? DefaultQuickEffect : _monstereffect ?? DefaultMonsterEffect, true, ShortName(monster));
        }

        private void Load(string dialogfilename)
        {
            DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(DialogsData));
            using (FileStream fs = Program.ReadFile("Dialogs", dialogfilename, "json"))
            {
                DialogsData data = (DialogsData)serializer.ReadObject(fs);
                _welcome = data.welcome;
                _deckerror = data.deckerror;
                _duelstart = data.duelstart;
                _newturn = data.newturn;
                _endturn = data.endturn;
                _directattack = data.directattack;
                _attack = data.attack;
                _ondirectattack = data.ondirectattack;
                _facedownmonstername = data.facedownmonstername;
                _activate = data.activate;
                _summon = data.summon;
                _setmonster = data.setmonster;
                _chaining = data.chaining;
                _surrender = data.surrender;
                _custom = data.custom;
                _fieldspell = data.fieldspell;
                _equipspell = data.equipspell;
                _spelltrap = data.spelltrap;
                _response = data.response;
                _countertrap = data.countertrap;
                _monstereffect = data.monstereffect;
                _quickeffect = data.quickeffect;
                _ritualspell = data.ritualspell;
            }
        }

        public void SendSorry()
        {
            InternalSendMessageForced(new[] { "Sorry, an error occurs." });
        }

        public void SendDeckSorry(string card)
        {
            if (card == "DECK")
                InternalSendMessageForced(new[] { "Deck illegal. Please check the database of your YGOPro and WindBot." });
            else
                InternalSendMessageForced(_deckerror, card);
        }

        public void SendWelcome()
        {
            InternalSendMessage(_welcome);
        }

        public void SendDuelStart()
        {
            InternalSendMessage(_duelstart);
        }

        public void SendNewTurn()
        {
            InternalSendMessage(_newturn);
        }

        public void SendEndTurn()
        {
            InternalSendMessage(_endturn);
        }

        // Bot Theater: the direct-attack lines (attacking directly, or being attacked directly)
        // are only said this often, in percent, so they don't repeat every turn.
        private const int DirectAttackChatChance = 50;
        // Bot Theater: how often, in percent, a "newturn" line is said.
        private const int NewTurnChatChance = 50;

        private static bool ChanceToSay(int percent)
        {
            return Program.Rand.Next(100) < percent;
        }

        public void SendDirectAttack(string attacker)
        {
            if (!ChanceToSay(DirectAttackChatChance))
                return;
            string target = OpponentName ?? "you";
            InternalSendMessage(_directattack, attacker, target, target);
        }

        public void SendAttack(string attacker, string defender)
        {
            if (defender=="monster")
            {
                defender = _facedownmonstername;
            }
            InternalSendMessage(_attack, attacker, defender, OpponentName ?? "you");
        }

        public void SendOnDirectAttack(string attacker)
        {
            if (!ChanceToSay(DirectAttackChatChance))
                return;
            if (string.IsNullOrEmpty(attacker))
            {
                attacker = _facedownmonstername;
            }
            // {1} is us (the player attacked), {2} the player who attacked
            InternalSendMessage(_ondirectattack, attacker, OwnName ?? "me", OpponentName ?? "you");
        }
        public void SendOnDirectAttack()
        {
            if (!ChanceToSay(DirectAttackChatChance))
                return;
            InternalSendMessage(_ondirectattack);
        }

        public void SendActivate(string spell)
        {
            InternalSendMessage(_activate, spell);
        }

        public void SendSummon(string monster)
        {
            if (FourPlayer)
            {
                SendFourPlayerLine(_summon, true, monster);
                return;
            }
            InternalSendMessage(_summon, monster);
        }

        public void SendSetMonster()
        {
            InternalSendMessage(_setmonster);
        }

        public void SendChaining(string card)
        {
            InternalSendMessage(_chaining, card);
        }

        public void SendSurrender()
        {
            InternalSendMessage(_surrender);
        }

        private void InternalSendMessage(IList<string> array, params object[] opts)
        {
            if (!_game._chat || FourPlayer)
                return;
            string message = PickLine(array, opts);
            if (!string.IsNullOrEmpty(message))
                _game.Chat(message);
        }

        private void InternalSendMessageForced(IList<string> array, params object[] opts)
        {
            string message = PickLine(array, opts);
            if (!string.IsNullOrEmpty(message))
                _game.Chat(message);
        }

        public void SendCustomChat(int index, params object[] opts)
        {
            if (!_game._chat || _custom == null || index < 0 || index >= _custom.Length)
                return;
            string message = FormatLine(_custom[index], opts);
            if (!string.IsNullOrEmpty(message))
                _game.Chat(message);
        }
    }
}
