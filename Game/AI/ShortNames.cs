using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using YGOSharp.OCGWrapper;

namespace WindBot.Game.AI
{
    /// <summary>
    /// Bot Theater: the archetype part of a monster's name, left out where Dialogs shortens names
    /// (the "attack", "monstereffect", "quickeffect" and "directattack" lines): "Ancient Gear
    /// Reactor Dragon" says "Reactor Dragon". A name that starts with the name of an archetype
    /// the card belongs to (its archetypes from cards.cdb, their names from the game's
    /// strings.conf) is said without it, and without a " - " after it. Dialogs/shortnames.txt
    /// lists the archetypes kept, beginnings always skipped and text taken out anywhere (read as
    /// each duel's lines are loaded); without that file nothing is skipped.
    /// </summary>
    public class ShortNames
    {
        // Read once and never changed after (shared by every bot in the process):
        // archetype code -> name (strings.conf's "!setname" lines)
        private static Dictionary<int, string> _archetypes;
        // card name -> its archetype codes (cards.cdb)
        private static Dictionary<string, long> _setcodes;
        private static readonly object _cacheLock = new object();

        private readonly bool _loaded;                              // shortnames.txt was there
        private readonly HashSet<string> _kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<KeyValuePair<string, string>> _skipped = new List<KeyValuePair<string, string>>();  // beginning, then what must follow ("" for anything)
        private readonly List<string> _takenOut = new List<string>();

        /// <summary>Reads Dialogs/shortnames.txt.</summary>
        public ShortNames()
        {
            string path = Path.Combine("Dialogs", "shortnames.txt");
            _loaded = File.Exists(path);
            if (!_loaded)
                return;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                if (line[0] == '+')
                {
                    string text = line.Substring(1);
                    int bar = text.IndexOf('|');
                    string start = (bar >= 0 ? text.Substring(0, bar) : text).Trim();
                    string then = bar >= 0 ? text.Substring(bar + 1).Trim() : "";
                    if (start.Length > 0)
                        _skipped.Add(new KeyValuePair<string, string>(start, then));
                }
                else if (line[0] == '-' && line.Length > 1)
                    _takenOut.Add(line.Substring(1).Trim());
                else
                    _kept.Add(line);
            }
        }

        /// <summary>
        /// The name without shortnames.txt's texts taken out anywhere ("/Assault Mode"); false if
        /// it has none. When it has one, that's the only shortening (see Dialogs.ShortName).
        /// </summary>
        public bool TakeOut(string name, out string shortened)
        {
            shortened = name;
            bool found = false;
            foreach (string text in _takenOut)
            {
                if (text.Length == 0)
                    continue;
                int at;
                while ((at = shortened.IndexOf(text, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    shortened = (shortened.Substring(0, at) + shortened.Substring(at + text.Length)).Trim();
                    found = true;
                }
            }
            if (!found || shortened.Length == 0)
            {
                shortened = name;
                return false;
            }
            return true;
        }

        /// <summary>The name without the archetype it starts with (see the class).</summary>
        public string Skip(string name)
        {
            if (!_loaded || string.IsNullOrEmpty(name))
                return name;
            long setcodes = SetcodesOf(name);

            // beginnings always skipped (the one that leaves least)
            string best = null;
            foreach (KeyValuePair<string, string> skip in _skipped)
            {
                string rest = RestAfter(name, skip.Key);
                if (rest == null || skip.Value.Length > 0 && !StartsWithWords(rest, skip.Value))
                    continue;
                if (best == null || rest.Length < best.Length)
                    best = rest;
            }
            if (best != null)
                return best;

            // the longest archetype name the name starts with, of the card's archetypes
            string longest = null;
            foreach (KeyValuePair<int, string> archetype in Archetypes())
            {
                string arch = archetype.Value;
                if ((longest == null || arch.Length > longest.Length) && StartsWithWords(name, arch)
                        && name.Length > arch.Length && BelongsTo(setcodes, archetype.Key))
                    longest = arch;
            }
            if (longest == null || IsKept(longest))
                return name;
            return RestAfter(name, longest) ?? name;
        }

        // Kept: listed, or its name starts with a listed one and a space ("Horus" keeps "Horus
        // the Black Flame Dragon").
        private bool IsKept(string archetype)
        {
            foreach (string kept in _kept)
                if (archetype.Equals(kept, StringComparison.OrdinalIgnoreCase)
                        || archetype.Length > kept.Length && archetype[kept.Length] == ' '
                            && archetype.StartsWith(kept, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        // text starts with words, ending there or at a space
        private static bool StartsWithWords(string text, string words)
        {
            return text.StartsWith(words, StringComparison.OrdinalIgnoreCase)
                && (text.Length == words.Length || text[words.Length] == ' ');
        }

        // What's left of the name after start, the spaces after it and a "- " (null if the name
        // doesn't start with it, or nothing would be left, or what's left would start with a
        // small letter or a sign: "Nekroz of ...", "Sky Striker Ace = Zero", or would be only a
        // level or a code: "Allure Queen LV7", "Batteryman AA", "Geargiano Mk-II").
        private static string RestAfter(string name, string start)
        {
            if (name.Length <= start.Length || !StartsWithWords(name, start))
                return null;
            int i = start.Length;
            while (i < name.Length && name[i] == ' ')
                ++i;
            if (i + 1 < name.Length && name[i] == '-' && name[i + 1] == ' ')
            {
                ++i;
                while (i < name.Length && name[i] == ' ')
                    ++i;
            }
            if (i >= name.Length)
                return null;
            char first = name[i];
            if (char.IsLower(first) || !char.IsLetterOrDigit(first) && first != '"' && first != '\u201C')
                return null;
            string rest = name.Substring(i).TrimEnd();
            return IsCode(rest) ? null : rest;
        }

        // Only a level or a code: every word has a digit ("LV7", "001", "GB-88") or is up to three
        // capitals ("C", "AAA", "DJJ"), or is such parts and bits of up to two letters joined by
        // "-" ("Mk-II").
        private static bool IsCode(string text)
        {
            string[] words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                return false;
            foreach (string word in words)
            {
                if (IsCodeWord(word))
                    continue;
                string[] parts = word.Split('-');
                if (parts.Length < 2)
                    return false;
                bool hasCode = false;
                foreach (string part in parts)
                {
                    if (IsCodeWord(part))
                    {
                        hasCode = true;
                        continue;
                    }
                    int letters = 0;
                    foreach (char c in part)
                        if (char.IsLetter(c))
                            ++letters;
                    if (part.Length == 0 || letters > 2)
                        return false;
                }
                if (!hasCode)
                    return false;
            }
            return true;
        }

        private static bool IsCodeWord(string word)
        {
            int letters = 0;
            bool small = false;
            foreach (char c in word)
            {
                if (char.IsDigit(c))
                    return true;
                if (char.IsLetter(c))
                {
                    ++letters;
                    if (!char.IsUpper(c))
                        small = true;
                }
            }
            return !small && letters > 0 && letters <= 3;
        }

        // Like the game's own check: a card in a sub-archetype (Elemental HERO) counts for the
        // main one (HERO) too.
        private static bool BelongsTo(long setcodes, int archetype)
        {
            ulong codes = (ulong)setcodes;
            for (int i = 0; i < 4; ++i, codes >>= 16)
            {
                int code = (int)(codes & 0xffff);
                if (code != 0 && (code & 0xfff) == (archetype & 0xfff)
                        && (code & 0xf000 & archetype) == (archetype & 0xf000))
                    return true;
            }
            return false;
        }

        private static long SetcodesOf(string name)
        {
            lock (_cacheLock)
            {
                if (_setcodes != null)
                    return Find(name);
                Dictionary<string, long> setcodes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (NamedCard card in NamedCardsManager.GetAllCards())
                    {
                        long known;
                        if (card != null && !string.IsNullOrEmpty(card.Name) && card.Setcode != 0
                                && !setcodes.TryGetValue(card.Name, out known))
                            setcodes[card.Name] = card.Setcode;
                    }
                }
                catch (Exception)
                {
                }
                _setcodes = setcodes;
                return Find(name);
            }
        }

        private static long Find(string name)
        {
            long found;
            return _setcodes.TryGetValue(name.Trim(), out found) ? found : 0;
        }

        // The game's strings.conf (WindBot's folder is inside the game's), and its expansions'.
        private static Dictionary<int, string> Archetypes()
        {
            lock (_cacheLock)
            {
                if (_archetypes == null)
                    _archetypes = ReadArchetypes();
                return _archetypes;
            }
        }

        private static Dictionary<int, string> ReadArchetypes()
        {
            Dictionary<int, string> archetypes = new Dictionary<int, string>();
            string[] paths =
            {
                Path.Combine("..", "strings.conf"),
                Path.Combine("..", "expansions", "strings.conf"),
                "strings.conf",
                Path.Combine("expansions", "strings.conf"),
            };
            foreach (string path in paths)
            {
                try
                {
                    if (!File.Exists(path))
                        continue;
                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        if (!line.StartsWith("!setname"))
                            continue;
                        string[] parts = line.Split(new[] { ' ', '\t' }, 3, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 3)
                            continue;
                        string hex = parts[1];
                        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                            hex = hex.Substring(2);
                        int code;
                        if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out code))
                            continue;
                        string archName = parts[2].Split('\t')[0].Trim();
                        if (archName.Length > 0)
                            archetypes[code] = archName;
                    }
                }
                catch (Exception)
                {
                }
            }
            return archetypes;
        }
    }
}
