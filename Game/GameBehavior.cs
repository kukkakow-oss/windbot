using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using WindBot.Game.AI;
using YGOSharp.Network;
using YGOSharp.Network.Enums;
using YGOSharp.Network.Utils;
using YGOSharp.OCGWrapper;
using YGOSharp.OCGWrapper.Enums;

namespace WindBot.Game
{
    public class GameBehavior
    {
        public GameClient Game { get; private set; }
        public YGOClient Connection { get; private set; }
        public Deck Deck { get; private set; }

        private GameAI _ai;

        private IDictionary<StocMessage, Action<BinaryReader>> _packets;
        private IDictionary<GameMessage, Action<BinaryReader>> _messages;

        private Room _room;
        private Duel _duel;
        private int _hand;
        private bool _debug;
        private bool _isTag;
        private bool _isFour;   // Bot Theater: a four-player free-for-all room
        // Bot Theater: a five-a-side room (two teams of five; see FiveDuel in the game). Our
        // member number in our team (0-4: turn order, and our column is 4 - it), the member now
        // playing for each side (0 us, 1 the opponents), and the lobby position of each side's
        // members (by the duel's own side numbering: side * 5 + member).
        private bool _isFive;
        private int _fiveMember;
        private readonly int[] _fiveActive = new int[2];
        private readonly int[] _fivePos = new int[10];
        private readonly int[] _seatLobby = { 0, 1, 2, 3, 4, 5 };    // four players (three-a-side: six): the lobby position of each seat's player
        private bool _isThree;  // Bot Theater: a three-a-side room (six players; kept like four players, see Duel.IsThreeASide)
        private bool _botDeckActive;
        // Bot Theater, tag duels: whether we take our team's first turn (we say an "endturn" line
        // at the end of each of our turns; our partner, who plays second, a "newturn" line at the
        // start of each of theirs). Found at our team's first Draw Phase: who plays a team's first
        // turn depends on the order of play (the second team hands over before its first turn
        // unless turns go clockwise).
        // Bot Theater: the "newturn" and "endturn" lines (see TurnLines).
        private bool _tagFirstMember;
        private bool _tagTeamStarted;
        private int _tagOrder;              // 0 not known yet, 1 clockwise (each team plays twice in a row), 2 the usual
        private bool _tagSwappedThisTurn;
        private bool _turnPhaseSeen;        // this turn's first phase has come
        private bool _endLineSaid;          // this turn's "endturn" line is said
        private string _turnPlayerName;     // who's playing this turn
        private string _previousTurnPlayerName;
        private bool _botDeckNeedsInitialHandSync;
        private bool _chatPlayerOrderSwapped;
        private int _select_hint;
        private ClientCard _lastActivatedCard;  // four players: the card whose effect may need an opponent
        private string _lastDirectAttackerOnBot;  // four players: what attacked us directly this phase (for the knocked-out line)
        private int _lastDirectAttackerSide = -1; // four players: and whose it was
        private int _turnSide = -1;               // four players: whose turn it is
        private string _lastBotAttacker;          // four players: our last monster to attack (for the victory line)
        private string _lastOutName;              // four players: the last opponent knocked out (for the victory line)
        private int _plannedDirectSide = -1;      // four players: the opponent we've decided to attack directly
        private string _lastBotSummoned;          // four players: our last monster summoned (for the victory line)
        private bool _victorySaid;
        private bool _knockedOutSaid;   // three-a-side: we've said our knocked-out line
        private GameMessage _lastMessage;

        // Bot Theater: optional pause before each visible decision, so the duel is
        // easier to follow. Set in milliseconds by the WINDBOT_DELAY_MS environment
        // variable, either a range ("100-300") or a single value ("200").
        private static readonly Random _delayRandom = new Random();
        private int _delayMin;
        private int _delayMax;

        // Bot Theater: which of the opponent team's players is playing for it right now
        // (0 = its lower lobby slot, 1 = its upper one), tracked through TAG_SWAP messages.
        private int _enemyActiveMember;

        // Bot Theater: set to 1 by the bot script when the game has "Tag: split zones" on.
        private readonly bool _splitZonesSetting =
            Environment.GetEnvironmentVariable("WINDBOT_SPLIT_ZONES") == "1";

        public GameBehavior(GameClient game)
        {
            Game = game;
            Connection = game.Connection;
            _hand = game.Hand;
            _debug = game.Debug;           
            _packets = new Dictionary<StocMessage, Action<BinaryReader>>();
            _messages = new Dictionary<GameMessage, Action<BinaryReader>>();
            RegisterPackets();

            _room = new Room();
            _duel = new Duel();

            _ai = new GameAI(Game, _duel);
            _ai.FourPlayerAttackDecided = OnBotAttackDecided;
            _ai.Executor = DecksManager.Instantiate(_ai, _duel);
            Game.SetDeckContext(_ai.Executor.GetType().Name);
            Deck = Deck.Load(Game.DeckFile ?? _ai.Executor.Deck);

            _select_hint = 0;
            ParseDelay(Environment.GetEnvironmentVariable("WINDBOT_DELAY_MS"));
        }

        private void ParseDelay(string text)
        {
            _delayMin = 0;
            _delayMax = 0;
            if (string.IsNullOrEmpty(text))
                return;
            string[] parts = text.Split('-');
            int min, max;
            if (!int.TryParse(parts[0].Trim(), out min))
                return;
            max = min;
            if (parts.Length > 1 && !int.TryParse(parts[1].Trim(), out max))
                max = min;
            if (min < 0)
                min = 0;
            if (max < min)
                max = min;
            _delayMin = min;
            _delayMax = max;
        }

        private void PauseBeforeAction()
        {
            if (_delayMax <= 0)
                return;
            int ms;
            lock (_delayRandom)
                ms = _delayRandom.Next(_delayMin, _delayMax + 1);
            if (_isThree)
                ms /= 2;    // three-a-side: half the pause, six players' turns take long enough
            if (ms > 0)
                Thread.Sleep(ms);
        }

        /// <summary>
        /// Who a protocol player number is for the AI: 0 the bot, 1 the opponent (in a four-player
        /// duel, any of the three). Use GetSide to find that player's cards.
        /// </summary>
        public int GetLocalPlayer(int player)
        {
            return _duel.GetLocalPlayer(player);
        }

        /// <summary>
        /// The side of a protocol player number, to find that player's cards (Duel.Sides). The same
        /// as GetLocalPlayer in two-player duels; 0-3 (the bot, then clockwise) with four players.
        /// </summary>
        private int GetSide(int player)
        {
            return _duel.GetSide(player);
        }

        private void TrackDeckMove(int cardId, int previousController, int previousLocation, int currentController, int currentLocation)
        {
            if (!_botDeckActive)
                return;

            bool leavesBotDeck = previousController == 0 && previousLocation == (int)CardLocation.Deck;
            bool entersBotDeck = currentController == 0 && currentLocation == (int)CardLocation.Deck;
            if (leavesBotDeck == entersBotDeck)
                return;

            if (leavesBotDeck)
                _duel.Fields[0].TrackRemoveFromDeck(cardId);
            else
                _duel.Fields[0].TrackAddToDeck(cardId);
        }

        private void ValidateBotDeckCount()
        {
            if (_botDeckActive)
                _duel.Fields[0].ValidateTrackedDeckCount(_duel.Fields[0].Deck.Count);
        }

        public void OnPacket(BinaryReader packet)
        {
            StocMessage id = (StocMessage)packet.ReadByte();
            Game.SetCurrentSTOCMessage(id.ToString());
            if (id == StocMessage.GameMsg)
            {
                GameMessage msg = (GameMessage)packet.ReadByte();
                Game.SetCurrentSTOCMessage(msg.ToString());
                if (_messages.ContainsKey(msg))
                {
                    if (msg == GameMessage.SelectIdleCmd || msg == GameMessage.SelectBattleCmd
                        || msg == GameMessage.SelectEffectYn || msg == GameMessage.SelectYesNo
                        || msg == GameMessage.SelectOption)
                        PauseBeforeAction();
                    // Four players: what the AI sees as "the opponent" is rebuilt from the three
                    // opponents' fields before and after every message.
                    _duel.RefreshEnemyView();
                    _messages[msg](packet);
                    _duel.RefreshEnemyView();
                }
                _lastMessage = msg;
                return;
            }
            if (_packets.ContainsKey(id))
                _packets[id](packet);
        }

        private void RegisterPackets()
        {
            _packets.Add(StocMessage.JoinGame, OnJoinGame);
            _packets.Add(StocMessage.TypeChange, OnTypeChange);
            _packets.Add(StocMessage.HsPlayerEnter, OnPlayerEnter);
            _packets.Add(StocMessage.HsPlayerChange, OnPlayerChange);
            _packets.Add(StocMessage.SelectHand, OnSelectHand);
            _packets.Add(StocMessage.SelectTp, OnSelectTp);
            _packets.Add(StocMessage.TimeLimit, OnTimeLimit);
            _packets.Add(StocMessage.Replay, OnReplay);
            _packets.Add(StocMessage.DuelEnd, OnDuelEnd);
            _packets.Add(StocMessage.Chat, OnChat);
            _packets.Add(StocMessage.ChangeSide, OnChangeSide);
            _packets.Add(StocMessage.ErrorMsg, OnErrorMsg);
            _packets.Add(StocMessage.TeammateSurrender, OnTeammateSurrender);

            _messages.Add(GameMessage.Retry, OnRetry);
            _messages.Add(GameMessage.Start, OnStart);
            _messages.Add(GameMessage.Hint, OnHint);
            _messages.Add(GameMessage.Win, OnWin);
            _messages.Add(GameMessage.Draw, OnDraw);
            _messages.Add(GameMessage.ShuffleDeck, OnShuffleDeck);
            _messages.Add(GameMessage.ShuffleHand, OnShuffleHand);
            _messages.Add(GameMessage.ShuffleExtra, OnShuffleExtra);
            _messages.Add(GameMessage.ShuffleSetCard, OnShuffleSetCard);
            _messages.Add(GameMessage.SwapGraveDeck, OnSwapGraveDeck);
            _messages.Add(GameMessage.ReverseDeck, OnReverseDeck);
            _messages.Add(GameMessage.TagSwap, OnTagSwap);
            _messages.Add(GameMessage.NewTurn, OnNewTurn);
            _messages.Add(GameMessage.NewPhase, OnNewPhase);
            _messages.Add(GameMessage.Damage, OnDamage);
            _messages.Add(GameMessage.PayLpCost, OnDamage);
            _messages.Add(GameMessage.Recover, OnRecover);
            _messages.Add(GameMessage.LpUpdate, OnLpUpdate);
            _messages.Add(GameMessage.Move, OnMove);
            _messages.Add(GameMessage.Swap, OnSwap);
            _messages.Add(GameMessage.Attack, OnAttack);
            _messages.Add(GameMessage.Battle, OnBattle);
            _messages.Add(GameMessage.AttackDisabled, OnAttackDisabled);
            _messages.Add(GameMessage.PosChange, OnPosChange);
            _messages.Add(GameMessage.Chaining, OnChaining);
            _messages.Add(GameMessage.ChainSolving, OnChainSolving);
            _messages.Add(GameMessage.ChainNegated, OnChainNegated);
            _messages.Add(GameMessage.ChainDisabled, OnChainDisabled);
            _messages.Add(GameMessage.ChainSolved, OnChainSolved);
            _messages.Add(GameMessage.ChainEnd, OnChainEnd);
            _messages.Add(GameMessage.Chained, OnChained);
            _messages.Add(GameMessage.SortCard, OnCardSorting);
            _messages.Add(GameMessage.SortChain, OnChainSorting);
            _messages.Add(GameMessage.UpdateCard, OnUpdateCard);
            _messages.Add(GameMessage.UpdateData, OnUpdateData);
            _messages.Add(GameMessage.BecomeTarget, OnBecomeTarget);
            _messages.Add(GameMessage.SelectBattleCmd, OnSelectBattleCmd);
            _messages.Add(GameMessage.SelectCard, OnSelectCard);
            _messages.Add(GameMessage.SelectUnselect, OnSelectUnselectCard);
            _messages.Add(GameMessage.SelectChain, OnSelectChain);
            _messages.Add(GameMessage.SelectCounter, OnSelectCounter);
            _messages.Add(GameMessage.SelectDisfield, OnSelectDisfield);
            _messages.Add(GameMessage.SelectEffectYn, OnSelectEffectYn);
            _messages.Add(GameMessage.SelectIdleCmd, OnSelectIdleCmd);
            _messages.Add(GameMessage.SelectOption, OnSelectOption);
            _messages.Add(GameMessage.SelectPlace, OnSelectPlace);
            _messages.Add(GameMessage.SelectPosition, OnSelectPosition);
            _messages.Add(GameMessage.SelectSum, OnSelectSum);
            _messages.Add(GameMessage.SelectTribute, OnSelectTribute);
            _messages.Add(GameMessage.SelectYesNo, OnSelectYesNo);
            _messages.Add(GameMessage.AnnounceAttrib, OnAnnounceAttrib);
            _messages.Add(GameMessage.AnnounceCard, OnAnnounceCard);
            _messages.Add(GameMessage.AnnounceNumber, OnAnnounceNumber);
            _messages.Add(GameMessage.AnnounceRace, OnAnnounceRace);
            _messages.Add(GameMessage.RockPaperScissors, OnRockPaperScissors);
            _messages.Add(GameMessage.Equip, OnEquip);
            _messages.Add(GameMessage.Unequip, OnUnEquip);
            _messages.Add(GameMessage.CardTarget, OnCardTarget);
            _messages.Add(GameMessage.CancelTarget, OnCancelTarget);
            _messages.Add(GameMessage.Summoning, OnSummoning);
            _messages.Add(GameMessage.Summoned, OnSummoned);
            _messages.Add(GameMessage.SpSummoning, OnSpSummoning);
            _messages.Add(GameMessage.SpSummoned, OnSpSummoned);
            _messages.Add(GameMessage.FlipSummoning, OnFlipSummoning);
            _messages.Add(GameMessage.FlipSummoned, OnSummoned);
            _messages.Add(GameMessage.ConfirmCards, OnConfirmCards);
            _messages.Add(GameMessage.PlayerHint, OnPlayerHint);
            _messages.Add(GameMessage.PlayerOut, OnPlayerOut);

            // ConfirmDecktop, DeckTop and ConfirmExtratop are intentionally not registered.
            // Effects that inspect or return cards may temporarily reveal cards in either Main Deck
            // or the opponent's face-down Extra Deck, but deck executors currently cannot rely on
            // that transient knowledge when making decisions.
        }

        private void OnJoinGame(BinaryReader packet)
        {
            /*int lflist = (int)*/ packet.ReadUInt32();
            /*int rule = */ packet.ReadByte();
            int mode = packet.ReadByte();
            int duel_rule = packet.ReadByte();
            _isTag = (mode == 2);
            _isThree = (mode == 5);
            _isFour = (mode == 3) || _isThree;
            _isFive = (mode == 4);
            _ai.Duel.IsNewRule = (duel_rule >= 4);
            _ai.Duel.IsNewRule2020 = (duel_rule >= 5);
            BinaryWriter deck = GamePacketFactory.Create(CtosMessage.UpdateDeck);
            deck.Write(Deck.Cards.Count + Deck.ExtraCards.Count);
            deck.Write(Deck.SideCards.Count);
            foreach (NamedCard card in Deck.Cards)
                deck.Write(card.Id);
            foreach (NamedCard card in Deck.ExtraCards)
                deck.Write(card.Id);
            foreach (NamedCard card in Deck.SideCards)
                deck.Write(card.Id);
            Connection.Send(deck);
            // Bot Theater: every mode uses the free-for-all line rules (and Dialogs/4ffa.json; see Dialogs).
            _ai.SetFourPlayerChat(true);
            _ai.OnJoinGame();
        }

        private void OnChangeSide(BinaryReader packet)
        {
            _chatPlayerOrderSwapped = false;
            BinaryWriter deck = GamePacketFactory.Create(CtosMessage.UpdateDeck);
            deck.Write(Deck.Cards.Count + Deck.ExtraCards.Count);
            deck.Write(Deck.SideCards.Count);
            foreach (NamedCard card in Deck.Cards)
                deck.Write(card.Id);
            foreach (NamedCard card in Deck.ExtraCards)
                deck.Write(card.Id);
            foreach (NamedCard card in Deck.SideCards)
                deck.Write(card.Id);
            Connection.Send(deck);
            _ai.OnJoinGame();
        }

        private void OnTypeChange(BinaryReader packet)
        {
            int type = packet.ReadByte();
            int pos = type & 0xF;
            // five-a-side rooms: ten places, lobby positions 0-6 and 8-10 (7 is a spectator);
            // three-a-side rooms: six places, 0-5
            if (pos < 0 || pos > (_isFive ? 10 : _isThree ? 5 : 3) || (_isFive && pos == 7))
            {
                Connection.Close();
                return;
            }
            _room.Position = pos;
            _room.IsHost = ((type >> 4) & 0xF) != 0;
            _room.IsReady[pos] = true;
            Connection.Send(CtosMessage.HsReady);
        }

        private void OnPlayerEnter(BinaryReader packet)
        {
            string name = packet.ReadUnicode(20);
            int pos = packet.ReadByte();
            if (pos < _room.Names.Length)
                _room.Names[pos] = name;
        }

        private void OnPlayerChange(BinaryReader packet)
        {
            int change = packet.ReadByte();
            int pos = (change >> 4) & 0xF;
            int state = change & 0xF;
            if (pos > 3 && !((_isFive || (_isThree && pos < 6)) && pos < _room.Names.Length))
                return;
            if (state < 8)
            {
                string oldname = _room.Names[pos];
                _room.Names[pos] = null;
                _room.Names[state] = oldname;
                _room.IsReady[pos] = false;
                _room.IsReady[state] = false;
            }
            else if (state == (int)PlayerChange.Ready)
                _room.IsReady[pos] = true;
            else if (state == (int)PlayerChange.NotReady)
                _room.IsReady[pos] = false;
            else if (state == (int)PlayerChange.Leave || state == (int)PlayerChange.Observe)
            {
                _room.IsReady[pos] = false;
                _room.Names[pos] = null;
            }

            bool allPlayersReady = _room.IsReady[0] && _room.IsReady[1] &&
                ((!_isTag && !_isFour) || (_room.IsReady[2] && _room.IsReady[3]));
            if (_isFive)
                for (int p = 0; p <= 10; ++p)
                    if (p != 7 && !_room.IsReady[p])
                        allPlayersReady = false;
            if (_room.IsHost && allPlayersReady)
                Connection.Send(CtosMessage.HsStart);
        }

        private void OnSelectHand(BinaryReader packet)
        {
            int result;
            if (_hand > 0)
                result = _hand;
            else
                result = _ai.OnRockPaperScissors();
            Connection.Send(CtosMessage.HandResult, (byte)result);
        }

        private void OnSelectTp(BinaryReader packet)
        {
            bool start = _ai.OnSelectHand();
            Connection.Send(CtosMessage.TpResult, (byte)(start ? 1 : 0));
        }

        private void OnTimeLimit(BinaryReader packet)
        {
            int player = GetLocalPlayer(packet.ReadByte());
            if (player == 0)
                Connection.Send(CtosMessage.TimeConfirm);
        }

        private void OnReplay(BinaryReader packet)
        {
            /*byte[] replay =*/ packet.ReadToEnd();

            /*
            const string directory = "Replays";
            if (!Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            string otherName = _room.Position == 0 ? _room.Names[1] : _room.Names[0];
            string file = DateTime.Now.ToString("yyyy-MM-dd.HH-mm.") + otherName + ".yrp";
            string fullname = Path.Combine(directory, file);

            if (Regex.IsMatch(file, @"^[\w\-. ]+$"))
                File.WriteAllBytes(fullname, replay);
            */

            //Connection.Close();
        }
        
        private void OnDuelEnd(BinaryReader packet)
        {
            Thread.Sleep(500);
            Connection.Close();
        }

        private void OnChat(BinaryReader packet)
        {
            if (Program.ServerMode) return;
            int player = packet.ReadUInt16();
            string message = packet.ReadUnicode(256);
            if (_isFive && player <= 10 && player != 7)
                Logger.DebugWriteLine((_room.Names[player] ?? "Player " + player) + " says: " + message);
            else if (player < 4 || (_isThree && player < 6))
            {
                int namePosition = player;
                if (_isFour && _duel.IsFourPlayer)
                    namePosition = _seatLobby[player];  // in the duel, chat is sent by seat
                else if (_chatPlayerOrderSwapped)
                    namePosition = _isTag ? player ^ 2 : 1 - player;
                string playerName = _room.Names[namePosition] ?? "Player " + namePosition;
                Logger.DebugWriteLine(playerName + " says: " + message);
            }
            else if (player == 8 || (player >= 11 && player <= 19))
                Logger.DebugWriteLine("System message(" + player + "): " + message);
            else
                Logger.DebugWriteLine("Spectator or unknown message(" + player + "): " + message);
        }

        private void OnErrorMsg(BinaryReader packet)
        {
            int msg = packet.ReadByte();
            // align
            packet.ReadByte();
            packet.ReadByte();
            packet.ReadByte();
            int pcode = packet.ReadInt32();
            Logger.DebugWriteLine("Error message received: " + msg + ", code: " + pcode);
            if (msg == 2) //ERRMSG_DECKERROR
            {
                int code = pcode & 0xFFFFFFF;
                int flag = pcode >> 28;
                if (flag <= 5) //DECKERROR_CARDCOUNT
                {
                    NamedCard card = NamedCard.Get(code);
                    if (card != null)
                        _ai.OnDeckError(card.Name);
                    else
                        _ai.OnDeckError("Unknown Card");
                }
                else
                    _ai.OnDeckError("DECK");
            }
            //Connection.Close();
        }

        private void OnTeammateSurrender(BinaryReader packet)
        {
            Thread.Sleep(500);
            Game.Surrender();
        }

        private void OnRetry(BinaryReader packet)
        {
            _ai.OnRetry();
            Connection.Close();
            Logger.WriteErrorLine("Got MSG_RETRY. Last message is " + _lastMessage);
        }

        private void OnHint(BinaryReader packet)
        {
            int type = packet.ReadByte();
            int player = GetLocalPlayer(packet.ReadByte());
            int data = packet.ReadInt32();
            if (type == 1) // HINT_EVENT
            {
                if (data == 24) // battling
                {
                    _duel.ClearUnderAttack();
                }
            }
            if (type == 3) // HINT_SELECTMSG
            {
                _select_hint = data;
            }
            if (type == 4) // HINT_OPSELECTED
            {
                // Record SelectOption announces on the current chain after activation and before resolution.
                if (_duel.SolvingChainIndex == 0 && _duel.CurrentChainInfo.Count > 0)
                    _duel.CurrentChainInfo[_duel.CurrentChainInfo.Count - 1].Announces.Add(data);
                _ai.OnReceivingAnnouce(player, data);
            }
            if (type == 20) // Bot Theater: HINT_BOT_CHAIN, what kind of activation our next chain link is
            {
                _ownChainKind = data;
            }
            if (type == 21) // Bot Theater: HINT_BOT_FUTILE, an effect in the list that comes next not to activate
            {
                _futile.Add(data);
            }
            if (type == 22) // Bot Theater: HINT_BOT_STATS, the categories of an effect in the list that comes next
            {
                _effectStats[data & 0xffff] = (data >> 16) & 0xf;
            }
            if (type == 23) // Bot Theater: HINT_BOT_EQUIP, which card our activation that equips will equip
            {
                _ai.OnEquipHint(data);
            }
            if (type == 11) // HINT_ZONE
            {
                Logger.DebugWriteLine("HINT_ZONE received: player=" + player + ", zone=" + data);
                _ai.OnHintZone(player, data);
            }
        }

        private void OnStart(BinaryReader packet)
        {
            int type = packet.ReadByte();
            if (_isFour)
            {
                OnStartFour(packet, type);
                return;
            }
            _duel.SetupTwoPlayer();
            _duel.IsFirst = (type & 0xF) == 0;
            // The server may reorder player types for turn order, while room names remain in lobby slots.
            int roomTeam = _isTag ? _room.Position / 2 : _room.Position;
            _chatPlayerOrderSwapped = !_isFive && roomTeam != (_duel.IsFirst ? 0 : 1);
            _duel.Turn = 0;
            _duel.LastChainLocation = 0;
            _duel.LastChainPlayer = -1;
            _duel.LastChainTargets.Clear();
            _duel.LastSummonedCards.Clear();
            _duel.LastSummonPlayer = -1;
            int duel_rule = packet.ReadByte();
            _ai.Duel.IsNewRule = (duel_rule >= 4);
            _ai.Duel.IsNewRule2020 = (duel_rule >= 5);
            _duel.DeckReversed = false;
            _duel.Fields[GetLocalPlayer(0)].LifePoints = packet.ReadInt32();
            _duel.Fields[GetLocalPlayer(1)].LifePoints = packet.ReadInt32();
            int deck = packet.ReadInt16();
            int extra = packet.ReadInt16();
            _duel.Fields[GetLocalPlayer(0)].Init(deck, extra, GetLocalPlayer(0));
            deck = packet.ReadInt16();
            extra = packet.ReadInt16();
            _duel.Fields[GetLocalPlayer(1)].Init(deck, extra, GetLocalPlayer(1));
            if (_isFive)
            {
                // Bot Theater, five-a-side: then our member number and each side's members'
                // lobby seats (0-9; positions skip 7).
                _fiveMember = packet.ReadByte();
                if (_fiveMember > 4)
                    _fiveMember = 0;
                for (int place = 0; place < 10; ++place)
                {
                    int seat = packet.ReadByte();
                    _fivePos[place] = seat < 7 ? seat : seat + 1;
                }
                _fiveActive[0] = 0;
                _fiveActive[1] = 0;
            }

            _duel.Fields[0].SetInitialDeck(Deck.Cards);
            // In tag duels the first team's lower lobby slot and the second team's upper
            // lobby slot begin with their physical deck active. Later TAG_SWAP messages
            // toggle the active teammate for that side.
            _botDeckActive = !_isTag || (_duel.IsFirst
                ? _room.Position % 2 == 0
                : _room.Position % 2 == 1);
            if (_isFive)   // five-a-side: each side's member 0 plays first
                _botDeckActive = _fiveMember == 0;
            _botDeckNeedsInitialHandSync = (_isTag || _isFive) && !_botDeckActive;
            _duel.Fields[0].DeckTrackingActive = _botDeckActive;
            _ai.IsActiveTeammate = _botDeckActive;  // Bot Theater: only the playing teammate reacts in chat
            _tagFirstMember = false;
            _tagTeamStarted = false;
            _tagOrder = 0;
            _tagSwappedThisTurn = false;
            _turnPhaseSeen = false;
            _endLineSaid = false;
            _turnPlayerName = null;
            _previousTurnPlayerName = null;
            // Bot Theater: {3} in a line is our tag partner
            _ai.SetPartnerName(_isTag && _room.Position >= 0 && _room.Position < 4 ? _room.Names[_room.Position ^ 1] : null);
            // The opponent team starts the same way: its lower slot if it goes first, its upper one if not.
            _enemyActiveMember = _duel.IsFirst ? 1 : 0;
            if (_isFive)
                _enemyActiveMember = 0;
            UpdateFacesPlayingOpponent();
            UpdateChatNames();
            // Bot Theater: split-zone tag duels. A team's lower lobby slot is its first player,
            // who has the left section of the field.
            _ai.SplitZones = (_isTag && _splitZonesSetting) || _isFive;
            _ai.LeftSection = _room.Position % 2 == 0;
            _ai.OwnColumn = _isFive ? 4 - _fiveMember : -1;   // five-a-side: one column each
            ValidateBotDeckCount();

            // in case of ending duel in chain's solving
            _duel.CurrentChain.Clear();
            _duel.CurrentChainInfo.Clear();
            _duel.ChainTargets.Clear();
            _duel.ChainTargetOnly.Clear();
            _duel.SummoningCards.Clear();
            _duel.SolvingChainIndex = 0;
            _duel.NegatedChainIndexList.Clear();

            if (_isFive)
            {
                Logger.DebugWriteLine("Five-a-side started: member " + _fiveMember + " (column " + (4 - _fiveMember)
                    + ") of the team that plays " + (_duel.IsFirst ? "first" : "second"));
            }
            else if (_isTag)
            {
                Logger.DebugWriteLine("Duel started: " + _room.Names[0] + " and " + _room.Names[1] +
                    " versus " + _room.Names[2] + " and " + _room.Names[3]);
            }
            else
            {
                Logger.DebugWriteLine("Duel started: " + _room.Names[0] + " versus " + _room.Names[1]);
            }
            _lastBotAttacker = null;
            _lastBotSummoned = null;
            _lastDirectAttackerOnBot = null;
            _ai.OnStart();
        }

        // Bot Theater, four-player free-for-all. The game's host sends its own MSG_START:
        // our seat (0-3; seat 0 goes first, then clockwise), the duel rule, the lobby position of
        // the player in each seat, each seat's LP, then each seat's Deck and Extra Deck sizes.
        private void OnStartFour(BinaryReader packet, int type)
        {
            int seat = type & 0xF;
            int seats = _isThree ? 6 : 4;
            _duel.SetupFourPlayer(seat < seats ? seat : 0, seats);
            _chatPlayerOrderSwapped = false;
            _duel.Turn = 0;
            _duel.LastChainLocation = 0;
            _duel.LastChainPlayer = -1;
            _duel.LastChainTargets.Clear();
            _duel.LastSummonedCards.Clear();
            _duel.LastSummonPlayer = -1;
            int duel_rule = packet.ReadByte();
            _ai.Duel.IsNewRule = (duel_rule >= 4);
            _ai.Duel.IsNewRule2020 = (duel_rule >= 5);
            _duel.DeckReversed = false;
            for (int s = 0; s < seats; ++s)
                _seatLobby[s] = packet.ReadByte() & (_isThree ? 7 : 3);
            int[] lifePoints = new int[seats];
            for (int s = 0; s < seats; ++s)
                lifePoints[s] = packet.ReadInt32();
            int[] decks = new int[seats], extras = new int[seats];
            for (int s = 0; s < seats; ++s)
            {
                decks[s] = packet.ReadInt16();
                extras[s] = packet.ReadInt16();
            }
            // Team matches: each seat's team, then each seat's name-box colour (one byte each).
            // Hosts before team matches sent neither: everyone for themselves. (Three-a-side: the
            // teams are seats 0-2 and 3-5.)
            int[] teams = new int[] { 0, 1, 2, 3, 4, 5 };
            if (packet.BaseStream.Length - packet.BaseStream.Position >= 2 * seats)
            {
                for (int s = 0; s < seats; ++s)
                    teams[s] = packet.ReadByte();
                for (int s = 0; s < seats; ++s)
                    packet.ReadByte();
            }
            if (_isThree)
                for (int s = 0; s < 6; ++s)
                    teams[s] = s / 3;
            _duel.SetTeams(teams);
            // Then 1 for Speed Square (the 7x7 field, where attacks follow the attacker's zone).
            _duel.IsSpeedSquare = packet.BaseStream.Length - packet.BaseStream.Position >= 1 && (packet.ReadByte() & 1) != 0;
            if (_duel.IsSpeedSquare)
                Logger.DebugWriteLine("Speed Square: attacks follow each monster's zone.");
            for (int s = 0; s < seats; ++s)
            {
                int side = GetSide(s);
                _duel.Sides[side].Init(decks[s], extras[s], _duel.View(side));
                _duel.Sides[side].LifePoints = lifePoints[s];
            }
            _duel.Fields[1].InitCombined(3);

            _duel.Fields[0].SetInitialDeck(Deck.Cards);
            _botDeckActive = true;
            _botDeckNeedsInitialHandSync = false;
            _duel.Fields[0].DeckTrackingActive = true;
            _ai.IsActiveTeammate = true;
            _enemyActiveMember = 0;
            _ai.FacesPlayingOpponent = true;
            _ai.SplitZones = false;
            _ai.LeftSection = true;
            ValidateBotDeckCount();

            _duel.CurrentChain.Clear();
            _duel.CurrentChainInfo.Clear();
            _duel.ChainTargets.Clear();
            _duel.ChainTargetOnly.Clear();
            _duel.SummoningCards.Clear();
            _duel.SolvingChainIndex = 0;
            _duel.NegatedChainIndexList.Clear();
            _duel.RefreshEnemyView();
            _lastDirectAttackerOnBot = null;
            _lastDirectAttackerSide = -1;
            _turnSide = -1;
            _lastBotAttacker = null;
            _lastBotSummoned = null;
            _lastOutName = null;
            _victorySaid = false;
            _knockedOutSaid = false;
            if (_isThree)
            {
                // Bot Theater, three-a-side: lines follow the tag rules. {3} is a teammate (the
                // centre player's partner is the right player; the side players' the centre), and
                // the opponent a line names is the player straight across.
                int team = seat / 3 * 3;
                _ai.SetPartnerName(SideName(GetSide(seat % 3 == 1 ? team : team + 1)));
                _ai.SetChatNames(SideName(GetSide(5 - seat)), SideName(0));
            }

            if (_isThree)
                Logger.DebugWriteLine("Three-a-side started in seat " + seat + " (" + (seat % 3 == 0 ? "right" : seat % 3 == 1 ? "centre" : "left")
                    + " player of the team that plays " + (seat < 3 ? "first" : "second") + "): " + _room.Names[_seatLobby[0]] + ", "
                    + _room.Names[_seatLobby[1]] + ", " + _room.Names[_seatLobby[2]] + " versus " + _room.Names[_seatLobby[3]] + ", "
                    + _room.Names[_seatLobby[4]] + ", " + _room.Names[_seatLobby[5]]);
            else
                Logger.DebugWriteLine("Free-for-all started in seat " + seat + ": " + _room.Names[_seatLobby[0]] + ", "
                    + _room.Names[_seatLobby[1]] + ", " + _room.Names[_seatLobby[2]] + ", " + _room.Names[_seatLobby[3]]);
            _ai.OnStart();
        }

        // Bot Theater, four players: a player is knocked out (player, reason).
        private void OnPlayerOut(BinaryReader packet)
        {
            int side = GetSide(packet.ReadByte());
            int reason = packet.ReadByte();
            if (side >= 0 && side < _duel.SeatCount)
                _duel.SideOut[side] = true;
            Logger.DebugWriteLine("Player out: side " + side + " (seat " + _duel.SeatOf(side) + "), reason " + reason);
            // Our line comes now, while the host pauses after a knock-out: when we're the one
            // knocked out, or when that leaves only us and our teammates (the duel is won: every
            // one of us still in says a victory line).
            if (_isThree)
            {
                // Three-a-side: a side player knocked out while their centre player is still in says
                // the knocked-out line ("ondirectattack"). When the centre player is knocked out the
                // team has lost: the centre player says it, and the teammates who go out with them
                // (reason 3) say nothing.
                bool centre = _duel.Seat % 3 == 1;
                if (side == 0 && !_knockedOutSaid && reason != 3
                    && (centre || !_duel.SideOut[GetSide(_duel.Seat / 3 * 3 + 1)]))
                {
                    _knockedOutSaid = true;
                    int bySide = _lastDirectAttackerSide > 0 ? _lastDirectAttackerSide : (_duel.IsOpponent(_turnSide) ? _turnSide : -1);
                    _ai.SayKnockedOut(_lastDirectAttackerOnBot, SideName(0), SideName(bySide));
                }
                else if (_duel.IsOpponent(side))
                    _lastOutName = SideName(side);
                if (side == 0 && _duel.Seat % 3 != 1)
                    _ai.SetPartnerName(SideName(GetSide(_duel.Seat / 3 * 3 + 1)));
                return;
            }
            if (side == 0)
            {
                // by whoever attacked us directly; else (battle damage, a card effect) the
                // opponent whose turn it is
                int bySide = _lastDirectAttackerSide > 0 ? _lastDirectAttackerSide : (_duel.IsOpponent(_turnSide) ? _turnSide : -1);
                _ai.SayKnockedOut(_lastDirectAttackerOnBot, SideName(0), SideName(bySide));
            }
            else if (_duel.IsOpponent(side))
                _lastOutName = SideName(side);
            if (_duel.IsOpponent(side) && !_duel.SideOut[0] && AllOpponentsOut() && !_victorySaid)
            {
                _victorySaid = true;
                _ai.SayVictory(VictoryMonsterName(), _lastOutName);
            }
        }

        // Four players: every opponent knocked out (our team has won).
        private bool AllOpponentsOut()
        {
            for (int side = 1; side < _duel.SeatCount; ++side)
                if (_duel.IsOpponent(side) && !_duel.SideOut[side])
                    return false;
            return true;
        }

        // For the victory line: our strongest face-up monster (five-a-side: in our own column), else
        // the last one that attacked, else the last one we summoned.
        private string VictoryMonsterName()
        {
            ClientCard best = _duel.Fields[0].GetMonsters()
                .Where(card => card.IsFaceup() && card.Name != null && (!_isFive || _ai.InOwnSection(card)))
                .OrderByDescending(card => card.Attack).FirstOrDefault();
            return best != null ? best.Name : (_lastBotAttacker ?? _lastBotSummoned);
        }

        private void OnWin(BinaryReader packet)
        {
            int winner = packet.ReadByte();
            int result = GetLocalPlayer(winner);
            if (!_isFour && winner >= 2)
                result = 2; // a draw
            if (_isFour)
            {
                // the winner's whole team wins (the message names its first player left)
                int side = GetSide(winner);
                result = side >= _duel.SeatCount ? 2 : (side == 0 || _duel.IsTeammate(side)) ? 0 : 1;
            }

            string otherName;
            if (_isThree)
            {
                otherName = "the other team";
            }
            else if (_isFour)
            {
                otherName = "three opponents";
            }
            else if (_isFive)
            {
                otherName = "the other team";
            }
            else if (_isTag)
            {
                int opponentTeamPosition = _room.Position < 2 ? 2 : 0;
                otherName = _room.Names[opponentTeamPosition] + " and " +
                    _room.Names[opponentTeamPosition + 1];
            }
            else
            {
                otherName = _room.Position == 0 ? _room.Names[1] : _room.Names[0];
            }
            if (_isThree)
            {
                // Three-a-side: the losing centre player has said the knocked-out line as they went
                // out (OnPlayerOut), or says it now if the duel was won some other way. One winner says
                // a victory line, naming the player across from them: the player whose turn it is if
                // they're on the winning team, else the winner across from them, else (out already)
                // the winning team's centre player.
                string across = SideName(GetSide(5 - _duel.Seat));
                if (result == 1 && _duel.Seat % 3 == 1 && !_knockedOutSaid)
                {
                    _knockedOutSaid = true;
                    _ai.SayKnockedOut(_lastDirectAttackerOnBot, SideName(0), across);
                }
                else if (result == 0)
                {
                    int turnSeat = _turnSide >= 0 ? _duel.SeatOf(_turnSide) : _duel.Seat;
                    int team = _duel.Seat / 3;
                    int speaker = team * 3 + 1;
                    if (turnSeat / 3 == team && !_duel.SideOut[GetSide(turnSeat)])
                        speaker = turnSeat;
                    else if ((5 - turnSeat) / 3 == team && !_duel.SideOut[GetSide(5 - turnSeat)])
                        speaker = 5 - turnSeat;
                    if (_duel.Seat == speaker)
                        _ai.SayVictory(VictoryMonsterName(), across);
                }
            }
            else if (_isFour && result == 0 && !_victorySaid && !_duel.SideOut[0])
            {
                // won without every opponent knocked out (a card that wins the duel)
                _victorySaid = true;
                _ai.SayVictory(VictoryMonsterName(), _lastOutName);
            }
            if (_isFive)
            {
                // Five-a-side: only the player taking the turn, and only if their team wins on it.
                if (result == 0 && _duel.Player == 0 && _botDeckActive)
                    _ai.SayVictory(VictoryMonsterName(), _chatOpponent);
            }
            else if (!_isFour && result != 2 && TagEndSpeaker())
            {
                // One-on-one and tag duels: the winners say a victory line naming the opponent
                // (in a tag duel the one across from them), the losers the knocked-out line ({0}
                // what attacked them directly, if that was the finishing blow; {1} themselves; {2}
                // the opponent). In a tag duel only one player a team speaks (TagEndSpeaker).
                if (result == 0)
                    _ai.SayVictory(VictoryMonsterName(), LineOpponent());
                else
                    _ai.SayKnockedOut(_lastDirectAttackerOnBot, OwnChatName(), LineOpponent());
            }
            string textResult = (result == 2 ? "Draw" : result == 0 ? "Win" : "Lose");
            Logger.DebugWriteLine("Duel finished against " + otherName + ", result: " + textResult);
        }

        // Bot Theater: at the end of a tag duel the game shows one speech bubble each side of the
        // screen, so one player a team speaks: the player whose turn it is, and from the other team
        // the player on the other side of the screen, which is the one in the same lobby slot (a
        // team's first player has the left of the field from its own side, so the two teams' first
        // players are on opposite sides of the screen). Everyone speaks in other duels.
        private bool TagEndSpeaker()
        {
            if (!_isTag)
                return true;
            if (_duel.Player == 0)
                return _botDeckActive;
            return _room.Position % 2 == _enemyActiveMember;
        }

        private void OnDraw(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            int count = packet.ReadByte();
            if (_debug)
                Logger.WriteLine("(" + player.ToString() + " draw " + count.ToString() + " card)");

            for (int i = 0; i < count; ++i)
            {
                int cardId = packet.ReadInt32() & 0x7fffffff;
                TrackDeckMove(cardId, player, (int)CardLocation.Deck, player, (int)CardLocation.Hand);
                int deckIndex = _duel.Sides[player].Deck.Count - 1;
                ClientCard card = _duel.Sides[player].Deck[deckIndex];
                _duel.Sides[player].Deck.RemoveAt(deckIndex);
                _duel.AddCard(CardLocation.Hand, card, player, -1, 0, cardId);
            }
            ValidateBotDeckCount();
            _ai.OnDraw(_duel.IsFourPlayer ? (player == 0 ? 0 : 1) : _duel.View(player));
        }

        private void OnShuffleDeck(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            foreach (ClientCard card in _duel.Sides[player].Deck)
                card.SetId(0);
        }

        private void OnShuffleHand(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            packet.ReadByte();
            foreach (ClientCard card in _duel.Sides[player].Hand)
                card.SetId(packet.ReadInt32());
        }

        private void OnShuffleExtra(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            packet.ReadByte();
            foreach (ClientCard card in _duel.Sides[player].ExtraDeck)
            {
                if (!card.IsFaceup())
                    card.SetId(packet.ReadInt32());
            }
        }

        private void OnShuffleSetCard(BinaryReader packet)
        {
            int location = packet.ReadByte();
            int count = packet.ReadByte();
            ClientCard[] list = new ClientCard[5];
            for (int i = 0; i < count; ++i)
            {
                int player = GetSide(packet.ReadByte());
                int loc = packet.ReadByte();
                int seq = packet.ReadByte();
                /*int sseq = */packet.ReadByte();
                ClientCard card = _duel.GetCard(player, (CardLocation)loc, seq);
                if (card == null) continue;
                list[i] = card;
                card.SetId(0);
            }
            for (int i = 0; i < count; ++i)
            {
                int player = GetSide(packet.ReadByte());
                int loc = packet.ReadByte();
                int seq = packet.ReadByte();
                /*int sseq = */packet.ReadByte();
                ClientCard card = list[i];
                if (loc == 0 || card == null) continue;
                ClientCard[] zone = (location == (int)CardLocation.MonsterZone) ? _duel.Sides[player].MonsterZone : _duel.Sides[player].SpellZone;
                int previousSequence = card.Sequence;
                ClientCard swappedCard = zone[seq];
                zone[previousSequence] = swappedCard;
                zone[seq] = card;
                card.Sequence = seq;
                if (swappedCard != null)
                    swappedCard.Sequence = previousSequence;
            }
        }

        private void OnSwapGraveDeck(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            ClientField field = _duel.Sides[player];
            IList<ClientCard> oldDeck = field.Deck.ToList();
            IList<ClientCard> oldGraveyard = field.Graveyard.ToList();
            if (player == 0 && _botDeckActive)
                field.TrackReplaceDeck(oldGraveyard.Where(card => card != null && !card.IsExtraCard()));
            field.Deck.Clear();
            field.Graveyard.Clear();

            int deckSequence = 0;
            int extraSequence = field.ExtraDeck.TakeWhile(card => !card.IsFaceup()).Count();
            foreach (ClientCard card in oldGraveyard)
            {
                card.LastLocation = CardLocation.Grave;
                if (card.IsExtraCard())
                {
                    _duel.AddCard(CardLocation.Extra, card, player, extraSequence++,
                        (int)CardPosition.FaceDownDefence, card.Id);
                }
                else
                {
                    _duel.AddCard(CardLocation.Deck, card, player, deckSequence++,
                        (int)CardPosition.FaceDownDefence, card.Id);
                }
            }

            int graveSequence = 0;
            foreach (ClientCard card in oldDeck)
            {
                card.LastLocation = CardLocation.Deck;
                _duel.AddCard(CardLocation.Grave, card, player, graveSequence++,
                    (int)CardPosition.FaceUp, card.Id);
            }
            ValidateBotDeckCount();
        }

        private void OnReverseDeck(BinaryReader packet)
        {
            // DeckReversed is currently unused by the bot.
            // YGOPro does not refresh deck card sequences on reverse.
            _duel.DeckReversed = !_duel.DeckReversed;
        }

        // Bot Theater: in tag duels, the "attacked directly" lines come from the player on the same
        // side of the screen as the opponent who's attacking. Teams face each other, so that's
        // the teammate in the other lobby slot from the attacker's (lower slot faces upper slot).
        private void UpdateFacesPlayingOpponent()
        {
            _ai.FacesPlayingOpponent = !_isTag || _room.Position % 2 == 1 - _enemyActiveMember;
            // Five-a-side: the opponents' member m has their column 4 - m, which faces our column
            // m, which is our member 4 - m's.
            if (_isFive)
                _ai.FacesPlayingOpponent = _fiveMember == 4 - _fiveActive[1];
        }

        // Five-a-side: the name of a side's member (side: 0 us, 1 the opponents).
        private string FiveName(int side, int member)
        {
            int duelSide = _duel.IsFirst ? side : 1 - side;
            int pos = _fivePos[duelSide * 5 + member];
            return pos >= 0 && pos < _room.Names.Length ? _room.Names[pos] : null;
        }

        // Bot Theater: the names for the attack lines' {1} and {2}: the opponent now playing, and
        // the player now playing on our side (in tag duels, us or our teammate).
        private void UpdateChatNames()
        {
            if (_isThree)
                return;	// three-a-side: set at the start (OnStartFour)
            if (_isFive)
            {
                _chatOpponent = FiveName(1, _fiveActive[1]);
                _chatOwn = FiveName(0, _fiveActive[0]);
                _ai.SetChatNames(_chatOpponent, _chatOwn);
                return;
            }
            if (_room.Position < 0 || _room.Position > 3)
                return;
            string opponent, own;
            if (_isTag)
            {
                opponent = _room.Names[(_room.Position < 2 ? 2 : 0) + _enemyActiveMember];
                own = _room.Names[_botDeckActive ? _room.Position : _room.Position ^ 1];
            }
            else
            {
                opponent = _room.Position == 0 ? _room.Names[1] : _room.Names[0];
                own = _room.Names[_room.Position];
            }
            _chatOpponent = opponent;
            _chatOwn = own;
            _ai.SetChatNames(LineOpponent(), own);
        }

        // Tag duels: the opponent directly across from us, in the other team's other lobby slot (a
        // team's first player has the left half of the field from its own side, so the first
        // players face the other team's second; on the screen the two are the portraits on the
        // same side).
        private string AcrossName()
        {
            if (_room.Position < 0 || _room.Position > 3)
                return _chatOpponent;
            return _room.Names[(_room.Position < 2 ? 2 : 0) + 1 - _room.Position % 2];
        }

        // The opponent our lines name: in tag duels the one across from us (as in five-a-side,
        // where we face the opponent across our column), else the opponent playing now.
        private string LineOpponent()
        {
            return _isTag ? AcrossName() : _chatOpponent;
        }

        // Two-player modes (one-on-one, tag, five-a-side): the opponent playing now, and the player
        // playing now on our side, for the lines.
        private string _chatOpponent;
        private string _chatOwn;

        // Five-a-side: the column (0-4, from its side's own left) of a Monster Zone (the Extra Monster
        // Zones are in columns 1 and 3).
        private static int ZoneColumn(int sequence)
        {
            return sequence == 5 ? 1 : sequence == 6 ? 3 : sequence;
        }

        // Two-player modes: this bot's own name.
        private string OwnChatName()
        {
            return _room.Position >= 0 && _room.Position < _room.Names.Length ? _room.Names[_room.Position] : null;
        }

        // Two-player modes: the opponent whose monster this is: in five-a-side the owner of its
        // column, in a split-zone tag duel the owner of its half (the middle column is the playing
        // member's), else the opponent across from us in a tag duel or the opponent playing now.
        private string EnemyOwnerName(ClientCard card)
        {
            if (card != null && card.Controller == 1 && (card.Location == CardLocation.MonsterZone || card.Location == CardLocation.SpellZone))
            {
                if (_isFive)
                    return FiveName(1, 4 - GameAI.ColumnOf(card)) ?? _chatOpponent;
                if (_isTag && _ai.SplitZones && _room.Position >= 0 && _room.Position < 4)
                {
                    int seq = card.Sequence;
                    bool monster = card.Location == CardLocation.MonsterZone;
                    bool left = seq < 2 || (monster ? seq == 5 : seq == 6);
                    bool right = (seq > 2 && seq < 5) || (monster ? seq == 6 : seq == 7);
                    int enemyFirst = _room.Position < 2 ? 2 : 0;    // the team's first player has the left half
                    if (left)
                        return _room.Names[enemyFirst];
                    if (right)
                        return _room.Names[enemyFirst + 1];
                    return _chatOpponent;   // the middle column: the playing member's
                }
            }
            return LineOpponent();
        }

        // Two-player modes: the opponent a direct attack is aimed at: in five-a-side the owner of
        // the column straight across (member m of ours faces their member 4 - m's column, which is
        // their member with our column's number), in a tag duel the opponent across from us, else
        // the opponent playing now.
        private string DirectTargetName()
        {
            if (_isFive && _ai.OwnColumn >= 0)
                return FiveName(1, _ai.OwnColumn) ?? _chatOpponent;
            return LineOpponent();
        }

        // Four players: we've decided on an attack, and the engine hasn't heard yet. The first
        // attack in a turn gets its line now, so it comes before the attack itself (the engine can
        // play the whole battle out before a line sent on MSG_ATTACK would get there). For a direct
        // attack we also decide here whom it's aimed at (an opponent that can be attacked directly,
        // the one with the fewest LP), so the line names the right player; ChooseOpponent sticks
        // to that when the engine asks.
        private void OnBotAttackDecided(ClientCard attacker, ClientCard defender)
        {
            if (attacker == null)
                return;
            if (!_isFour)
            {
                // two-player modes: the same lines, naming the opponent attacked
                if (defender != null)
                    _ai.SayChosenAttack(attacker.Name, defender.Name, EnemyOwnerName(defender), false);
                else
                    _ai.SayChosenAttack(attacker.Name, null, DirectTargetName(), true);
                return;
            }
            if (defender != null)
            {
                _plannedDirectSide = -1;
                _ai.SayChosenAttack(attacker.Name, defender.Name, SideName(SideOfMonster(defender)), false);
            }
            else
            {
                _plannedDirectSide = PlanDirectTarget();
                _ai.SayChosenAttack(attacker.Name, null, SideName(_plannedDirectSide), true);
            }
        }

        // Four players: the side whose monster zones hold this card (-1 if none).
        private int SideOfMonster(ClientCard card)
        {
            for (int side = 1; side < _duel.SeatCount; ++side)
                if (_duel.Sides[side].MonsterZone.Contains(card))
                    return side;
            return -1;
        }

        // Four players: whom a direct attack goes to: an opponent with no monsters if there is
        // one, and of those the one with the fewest LP.
        private int PlanDirectTarget()
        {
            int best = -1;
            bool bestOpen = false;
            for (int side = 1; side < _duel.SeatCount; ++side)
            {
                if (_duel.SideOut[side] || !_duel.IsOpponent(side) || _duel.Sides[side].Hand == null)
                    continue;
                // (three-a-side: open only with no monster in any of their three Monster Zones)
                bool open = _duel.IsThreeASide ? _duel.ThreeZonesEmpty(side, null) : _duel.Sides[side].GetMonsterCount() == 0;
                if (best < 0 || (open && !bestOpen)
                    || (open == bestOpen && _duel.Sides[side].LifePoints < _duel.Sides[best].LifePoints))
                {
                    best = side;
                    bestOpen = open;
                }
            }
            return best;
        }

        // Four players: the name of the player on that side.
        private string SideName(int side)
        {
            if (side < 0 || side >= _duel.SeatCount)
                return null;
            return _room.Names[_seatLobby[_duel.SeatOf(side)]];
        }

        private void OnTagSwap(BinaryReader packet)
        {
            int player = GetLocalPlayer(packet.ReadByte());
            int mcount = packet.ReadByte();
            int ecount = packet.ReadByte();
            int pcount = packet.ReadByte();
            int hcount = packet.ReadByte();
            /*int topcode = */ packet.ReadInt32();
            ClientField field = _duel.Sides[player];
            _tagSwappedThisTurn = true;

            if (player == 0)
            {
                if (_botDeckActive)
                    ValidateBotDeckCount();
                if (_isFive)
                {
                    // five-a-side: our team's next member takes over
                    _fiveActive[0] = (_fiveActive[0] + 1) % 5;
                    _botDeckActive = _fiveActive[0] == _fiveMember;
                }
                else
                    _botDeckActive = !_botDeckActive;
                field.DeckTrackingActive = _botDeckActive;
                _ai.IsActiveTeammate = _botDeckActive;  // Bot Theater: only the playing teammate reacts in chat
            }
            else
            {
                if (_isFive)
                    _fiveActive[1] = (_fiveActive[1] + 1) % 5;
                else
                    _enemyActiveMember ^= 1;
                UpdateFacesPlayingOpponent();
            }
            UpdateChatNames();

            field.Deck.Clear();
            for (int i = 0; i < mcount; ++i)
            {
                ClientCard card = new ClientCard(0, CardLocation.Deck, i, (int)CardPosition.FaceDownDefence);
                card.Owner = player;
                card.Controller = player;
                field.Deck.Add(card);
            }

            field.Hand.Clear();
            for (int i = 0; i < hcount; ++i)
            {
                uint encodedCode = packet.ReadUInt32();
                int code = (int)(encodedCode & 0x7fffffff);
                // ocgcore draws an inactive tag partner's opening hand without sending DRAW
                // to that client, so its first visible hand must be deducted here.
                if (player == 0 && _botDeckActive && _botDeckNeedsInitialHandSync)
                    field.TrackRemoveFromDeck(code);
                int position = (encodedCode & 0x80000000) != 0
                    ? (int)CardPosition.FaceUp
                    : (int)CardPosition.FaceDown;
                ClientCard card = new ClientCard(code, CardLocation.Hand, i, position);
                card.Owner = player;
                card.Controller = player;
                field.Hand.Add(card);
            }

            field.ExtraDeck.Clear();
            int faceupSequence = Math.Max(0, ecount - pcount);
            for (int i = 0; i < ecount; ++i)
            {
                uint encodedCode = packet.ReadUInt32();
                int code = (int)(encodedCode & 0x7fffffff);
                bool isFaceup = i >= faceupSequence || (encodedCode & 0x80000000) != 0;
                int position = isFaceup
                    ? (int)CardPosition.FaceUpDefence
                    : (int)CardPosition.FaceDownDefence;
                ClientCard card = new ClientCard(code, CardLocation.Extra, i, position);
                card.Owner = player;
                card.Controller = player;
                field.ExtraDeck.Add(card);
            }
            if (player == 0)
            {
                if (_botDeckActive)
                    _botDeckNeedsInitialHandSync = false;
                ValidateBotDeckCount();
            }
        }

        private void OnNewTurn(BinaryReader packet)
        {
            _duel.Turn++;
            _tagSwappedThisTurn = false;
            _turnPhaseSeen = false;
            _endLineSaid = false;
            _previousTurnPlayerName = _turnPlayerName;
            int turnPlayer = packet.ReadByte();
            _duel.Player = GetLocalPlayer(turnPlayer);
            if (_duel.IsFourPlayer)
                _turnSide = GetSide(turnPlayer);
            if (_isFive)
            {
                // five-a-side: the victory line's monster comes from the winning turn itself
                _lastBotAttacker = null;
                _lastBotSummoned = null;
            }
            _ai.OnNewTurn();
        }

        private void OnNewPhase(BinaryReader packet)
        {
            _duel.Phase = (DuelPhase)packet.ReadInt16();
            TurnLines();
            if (_debug && _duel.Phase == DuelPhase.Standby)
            {
                Logger.WriteLine("*********Bot Hand*********");
                foreach (ClientCard card in _duel.Fields[0].Hand)
                {
                    Logger.WriteLine(card.Name);
                }
                Logger.WriteLine("*********Bot Spell*********");
                foreach (ClientCard card in _duel.Fields[0].SpellZone)
                {
                    Logger.WriteLine(card?.Name);
                }
                Logger.WriteLine("*********Bot Monster*********");
                foreach (ClientCard card in _duel.Fields[0].MonsterZone)
                {
                    Logger.WriteLine(card?.Name);
                }
                Logger.WriteLine("*********Finish*********");
            }
            if (_debug)
                Logger.WriteLine("(Go to " + (_duel.Phase.ToString()) + ")");
            _duel.LastSummonPlayer = -1;
            _duel.SummoningCards.Clear();
            _duel.LastSummonedCards.Clear();
            _duel.ClearBattle();
            _lastDirectAttackerOnBot = null;
            _lastDirectAttackerSide = -1;
            List<ClientCard> monsters = _duel.Fields[0].GetMonsters();
            foreach (ClientCard monster in monsters)
            {
                monster.Attacked = false;
            }
            _select_hint = 0;
            _ai.OnNewPhase();
        }

        // Bot Theater: the turn lines. The player whose turn it is says a "newturn" line as it starts
        // ({3}: who played the turn before; none on the duel's first turn) and an "endturn" line
        // as it ends ({3}: who plays next).
        // Tag duels are different: when a team's first player ends their turn they say an
        // "endturn" line, and when its second player starts theirs they say a "newturn" line. In
        // the clockwise order each team plays twice in a row after the first turn (an
        // even-numbered turn, then the odd one after it), so the player of the even turn hands
        // over to their partner; the duel's first turn is played alone and gets neither line. In
        // the usual order the teams take turns, and the player who played the team's first turn
        // is its first player. The game doesn't tell the bots which order it is, but it shows at
        // turn 2: in the clockwise order that turn's team doesn't swap players at its start.
        // The "endturn" line is said when we choose to go to the End Phase (SayEndTurnLine), so it
        // reaches the game before the End Phase does: the game goes straight on into the next turn
        // without waiting for anyone, and a line said once the End Phase had come would only be
        // shown after the hands had switched. If the turn gets to its End Phase some other way,
        // the line is said then.
        private void TurnLines()
        {
            bool firstPhase = !_turnPhaseSeen;
            _turnPhaseSeen = true;
            if (firstPhase)
                _turnPlayerName = TurnPlayerName();
            if (_isTag)
            {
                if (firstPhase && _duel.Turn == 2 && _tagOrder == 0)
                    _tagOrder = _tagSwappedThisTurn ? 2 : 1;
                if (firstPhase && _duel.Player == 0 && !_tagTeamStarted)
                {
                    _tagTeamStarted = true;
                    _tagFirstMember = _botDeckActive;
                }
            }
            if (!OurTurn())
                return;
            if (_duel.Phase == DuelPhase.End)
                SayEndTurnLine();
            else if (firstPhase && NewTurnLineDue())
                _ai.SayTurnLine(true, _previousTurnPlayerName);
        }

        // Whether it's our own turn (in tag duels and five-a-side, our team's and we're playing it).
        private bool OurTurn()
        {
            if (_duel.IsFourPlayer)
                return _turnSide == 0;
            return _duel.Player == 0 && _botDeckActive;
        }

        private bool NewTurnLineDue()
        {
            if (_isThree)
                return _duel.Turn > 1 && _duel.IsTeammate(NeighbourTurnSide(-1));	// tag rules: taking over from a teammate
            if (_isTag)
                return _tagOrder == 1 ? _duel.Turn % 2 == 1 && _duel.Turn > 1 : _tagOrder == 2 && !_tagFirstMember;
            return _duel.Turn > 1;
        }

        // Three-a-side: the side of the player who played before us (step -1) or plays after us (+1),
        // counting only players still in the duel.
        private int NeighbourTurnSide(int step)
        {
            int n = _duel.SeatCount;
            for (int k = 1; k < n; ++k)
            {
                int side = ((step * k) % n + n) % n;
                if (!_duel.SideOut[side])
                    return side;
            }
            return 0;
        }

        private bool EndTurnLineDue()
        {
            if (_isThree)
                return _duel.IsTeammate(NeighbourTurnSide(1));	// tag rules: handing over to a teammate
            if (_isTag)
                return _tagOrder == 1 ? _duel.Turn % 2 == 0 : _tagOrder == 2 && _tagFirstMember;
            return true;
        }

        // Our "endturn" line, if we say one this turn and haven't yet.
        private void SayEndTurnLine()
        {
            if (_endLineSaid || !OurTurn() || !EndTurnLineDue())
                return;
            _endLineSaid = true;
            _ai.SayTurnLine(false, NextTurnPlayerName());
        }

        // The name of the player whose turn it is (at the turn's first phase, when any change of
        // player for it has been made).
        private string TurnPlayerName()
        {
            if (_duel.IsFourPlayer)
                return SideName(_turnSide);
            return _duel.Player == 0 ? _chatOwn : _chatOpponent;
        }

        // On our turn: the name of the player who plays next.
        private string NextTurnPlayerName()
        {
            if (_duel.IsFourPlayer)
            {
                // the next player round the table still in the duel
                for (int k = 1; k < _duel.SeatCount; ++k)
                {
                    int side = (_turnSide + k) % _duel.SeatCount;
                    if (!_duel.SideOut[side])
                        return SideName(side);
                }
                return null;
            }
            if (_isFive)
            {
                // five turns a side: our next member, or after the fifth the opponents' next one
                // (their first turn of the duel is their first member's)
                if (_duel.Turn % 5 != 0)
                    return FiveName(0, (_fiveActive[0] + 1) % 5);
                return FiveName(1, _duel.Turn == 5 ? _fiveActive[1] : (_fiveActive[1] + 1) % 5);
            }
            if (_isTag && _room.Position >= 0 && _room.Position < 4)
            {
                if (_tagOrder == 1 && _duel.Turn % 2 == 0)
                    return _room.Names[_room.Position ^ 1];    // our partner, playing the second of our two turns
                // the other team: it changes players at the start of its turn, except at turn 2 in the clockwise order
                bool swap = _duel.Turn + 1 > (_tagOrder == 1 ? 2 : 1);
                int member = swap ? 1 - _enemyActiveMember : _enemyActiveMember;
                return _room.Names[(_room.Position < 2 ? 2 : 0) + member];
            }
            return _chatOpponent;
        }

        private void OnDamage(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            int final = _duel.Sides[player].LifePoints - packet.ReadInt32();
            if (final < 0) final = 0;
            if (_debug)
                Logger.WriteLine("(" + player.ToString() + " got damage , LifePoint left = " + final.ToString() + ")");
            _duel.Sides[player].LifePoints = final;
        }

        private void OnRecover(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            int final = _duel.Sides[player].LifePoints + packet.ReadInt32();
            if (_debug)
                Logger.WriteLine("(" + player.ToString() + " got healed , LifePoint left = " + final.ToString() + ")");
            _duel.Sides[player].LifePoints = final;
        }

        private void OnLpUpdate(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            _duel.Sides[player].LifePoints = packet.ReadInt32();
        }

        private void OnMove(BinaryReader packet)
        {
            // MSG_MOVE stores an overlay material's index in the position byte and combines
            // CardLocation.Overlay with the host card's zone in the location byte.
            int cardId = packet.ReadInt32();
            int previousControler = GetSide(packet.ReadByte());
            int previousLocation = packet.ReadByte();
            int previousSequence = packet.ReadSByte();
            int previousPosition = packet.ReadByte();
            int currentControler = GetSide(packet.ReadByte());
            int currentLocation = packet.ReadByte();
            int currentSequence = packet.ReadSByte();
            int currentPosition = packet.ReadByte();
            int reason = packet.ReadInt32();

            // Five-a-side: a monster in our own column destroyed by battle (ours, whether it attacked
            // or was attacked; when both monsters are destroyed, both players speak): the
            // "attacked directly" line, {0} the monster that destroyed it, {1} us, {2} its owner
            // (battles are straight across, so the owner of the column facing ours).
            const int ReasonDestroy = 0x1, ReasonBattle = 0x20;
            if (_isFive && previousControler == 0 && previousLocation == (int)CardLocation.MonsterZone
                && (reason & (ReasonDestroy | ReasonBattle)) == (ReasonDestroy | ReasonBattle)
                && _ai.OwnColumn >= 0 && ZoneColumn(previousSequence) == _ai.OwnColumn)
            {
                ClientCard destroyer = _duel.Fields[1].BattlingMonster;
                _ai.SayKnockedOut(destroyer?.Name, OwnChatName(), DirectTargetName());
            }

            // Keep logical locations for AI callbacks. The compound protocol locations are
            // still needed below to find the host card and the material by index.
            int previousMoveLocation = (previousLocation & (int)CardLocation.Overlay) != 0
                ? (int)CardLocation.Overlay
                : previousLocation;
            int currentMoveLocation = (currentLocation & (int)CardLocation.Overlay) != 0
                ? (int)CardLocation.Overlay
                : currentLocation;

            // GetCard uses previousPosition as the material index when previousLocation has
            // the Overlay flag. Overlay materials are otherwise stored only as IDs on their host.
            ClientCard card = _duel.GetCard(previousControler, previousLocation, previousSequence, previousPosition);
            if (card != null)
            {
                card.LastLocation = (CardLocation)previousLocation;
                if (previousLocation != currentLocation)
                {
                    card.ClearEquipRelations();
                    card.ClearCardTargets();
                }
            }
            int trackedCardId = cardId;
            if (trackedCardId == 0 && card != null)
                trackedCardId = card.Id;
            TrackDeckMove(trackedCardId, previousControler, previousLocation, currentControler, currentLocation);
            if ((previousLocation & (int)CardLocation.Overlay) != 0)
            {
                // Detach by index rather than ID because a host may have multiple materials
                // with the same card ID. GetCard reconstructed the material object above.
                int overlayTargetLocation = previousLocation & 0x7f;
                ClientCard overlayTarget = _duel.GetCard(previousControler, (CardLocation)overlayTargetLocation, previousSequence);
                if (overlayTarget != null && previousPosition < overlayTarget.Overlays.Count)
                {
                    if (_debug)
                        Logger.WriteLine("(" + previousControler.ToString() + " 's " + (overlayTarget.Name ?? "UnKnowCard") + " deattach " + (NamedCard.Get(cardId)?.Name) + ")");
                    overlayTarget.Overlays.RemoveAt(previousPosition);
                }
                if (card == null)
                    card = new ClientCard(cardId, CardLocation.Overlay, 0, 0);
                card.LastLocation = CardLocation.Overlay;
                // The reconstructed material is not present in any regular field list. Route it
                // through the same add path as a newly appearing card if it leaves the overlay.
                previousLocation = 0;
            }
            else
                _duel.RemoveCard((CardLocation)previousLocation, card, previousControler, previousSequence);

            if ((currentLocation & (int)CardLocation.Overlay) != 0)
            {
                // WindBot stores attached materials only as IDs on the host, so Duel no longer
                // retains this ClientCard. Normalize it for OnMove and any executor references to it.
                int overlayTargetLocation = currentLocation & 0x7f;
                ClientCard overlayTarget = _duel.GetCard(currentControler, (CardLocation)overlayTargetLocation, currentSequence);
                if (overlayTarget != null)
                {
                    if (_debug)
                        Logger.WriteLine("(" + previousControler.ToString() + " 's " + (overlayTarget.Name ?? "UnKnowCard") + " overlay " + (NamedCard.Get(cardId)?.Name) + ")");
                    overlayTarget.Overlays.Add(cardId);
                }
                if (card != null)
                {
                    card.SetId(cardId);
                    card.Location = CardLocation.Overlay;
                    card.Sequence = currentPosition;
                    card.Position = 0;
                    card.Controller = _duel.View(currentControler);
                }
            }
            else
            {
                if (previousLocation == 0)
                {
                    if (_debug)
                        Logger.WriteLine("(" + previousControler.ToString() + " 's " + (NamedCard.Get(cardId)?.Name)
                        + " appear in " + (CardLocation)currentLocation + ")");
                    // Reuse a reconstructed overlay material so its LastLocation survives the
                    // move. For a genuinely new card, create the client object before adding it.
                    if (card == null)
                        card = new ClientCard(cardId, (CardLocation)currentLocation, currentSequence, currentPosition);
                    _duel.AddCard((CardLocation)currentLocation, card, currentControler, currentSequence, currentPosition, cardId);
                }
                else
                {
                    _duel.AddCard((CardLocation)currentLocation, card, currentControler, currentSequence, currentPosition, cardId);
                    if (card != null && previousLocation != currentLocation)
                        card.IsSpecialSummoned = false;
                    if (_debug && card != null)
                        Logger.WriteLine("(" + previousControler.ToString() + " 's " + (card.Name ?? "UnKnowCard")
                        + " from " +
                        (CardLocation)previousLocation + " move to " + (CardLocation)currentLocation + ")");
                }
            }

            // Report Overlay as the material's location instead of the encoded host zone. This
            // prevents deck executors from treating material attachment as entry to a field zone.
            ValidateBotDeckCount();
            _duel.RefreshEnemyView();
            _ai.OnMove(card, _duel.View(previousControler), previousMoveLocation, _duel.View(currentControler), currentMoveLocation);
        }

        private void OnSwap(BinaryReader packet)
        {
            int cardId1 = packet.ReadInt32();
            int controler1 = GetSide(packet.ReadByte());
            int location1 = packet.ReadByte();
            int sequence1 = packet.ReadByte();
            packet.ReadByte();
            int cardId2 = packet.ReadInt32();
            int controler2 = GetSide(packet.ReadByte());
            int location2 = packet.ReadByte();
            int sequence2 = packet.ReadByte();
            packet.ReadByte();
            ClientCard card1 = _duel.GetCard(controler1, (CardLocation)location1, sequence1);
            ClientCard card2 = _duel.GetCard(controler2, (CardLocation)location2, sequence2);
            if (card1 == null || card2 == null) return;
            int trackedCardId1 = cardId1 != 0 ? cardId1 : card1.Id;
            int trackedCardId2 = cardId2 != 0 ? cardId2 : card2.Id;
            TrackDeckMove(trackedCardId1, controler1, location1, controler2, location2);
            TrackDeckMove(trackedCardId2, controler2, location2, controler1, location1);
            _duel.RemoveCard((CardLocation)location1, card1, controler1, sequence1);
            _duel.RemoveCard((CardLocation)location2, card2, controler2, sequence2);
            _duel.AddCard((CardLocation)location2, card1, controler2, sequence2, card1.Position, cardId1);
            _duel.AddCard((CardLocation)location1, card2, controler1, sequence1, card2.Position, cardId2);
            ValidateBotDeckCount();
        }

        private void OnAttack(BinaryReader packet)
        {
            int ca = GetSide(packet.ReadByte());
            int la = packet.ReadByte();
            int sa = packet.ReadByte();
            packet.ReadByte(); //
            int cd = GetSide(packet.ReadByte());
            int ld = packet.ReadByte();
            int sd = packet.ReadByte();
            packet.ReadByte(); //

            ClientCard attackcard = _duel.GetCard(ca, (CardLocation)la, sa);
            ClientCard defendcard = _duel.GetCard(cd, (CardLocation)ld, sd);
            _duel.CurrentAttacker = attackcard;
            _duel.CurrentDefender = ld == 0 ? null : defendcard;
            _duel.CurrentAttackedSide = cd;
            if (_debug)
            {
                if (defendcard == null) Logger.WriteLine("(" + (attackcard.Name ?? "UnKnowCard") + " direct attack!!)");
                else Logger.WriteLine("(" + ca.ToString() + " 's " + (attackcard.Name ?? "UnKnowCard") + " attack  " + cd.ToString() + " 's " + (defendcard.Name ?? "UnKnowCard") + ")");
            }                
            if (_duel.IsFourPlayer)
            {
                // Four players: the side attacked is the one named in the message (for a direct
                // attack, the player attacked). The AI's view: the bot's monster against an
                // opponent's, or for a battle between two opponents, the attacker as the opponent's.
                if (ca >= 0 && ca < _duel.SeatCount)
                    _duel.Sides[ca].BattlingMonster = attackcard;
                if (cd >= 0 && cd < _duel.SeatCount)
                {
                    _duel.Sides[cd].BattlingMonster = defendcard;
                    _duel.Sides[cd].UnderAttack = true;
                }
                bool ours = ca == 0 || _duel.IsTeammate(ca);  // our attack, or a teammate's
                _duel.Fields[1].BattlingMonster = ours ? defendcard : attackcard;
                if (ours)
                    _duel.Fields[1].UnderAttack = true;
            }
            else
            {
                _duel.Fields[attackcard.Controller].BattlingMonster = attackcard;
                _duel.Fields[1 - attackcard.Controller].BattlingMonster = defendcard;
                _duel.Fields[1 - attackcard.Controller].UnderAttack = true;
            }
            if (_duel.IsFourPlayer)
            {
                if (ca == 0)
                {
                    _lastBotAttacker = attackcard?.Name;
                    _plannedDirectSide = -1;
                    // our first attack this turn, if we didn't say its line when deciding on it
                    // (OnBotAttackDecided): a line naming what (or who) we're attacking
                    _ai.OnFourPlayerAttack(attackcard?.Name, ld == 0 ? null : defendcard?.Name, SideName(cd), ld == 0);
                }
                else if (ld == 0 && cd == 0)
                {
                    _lastDirectAttackerOnBot = attackcard?.Name;
                    _lastDirectAttackerSide = ca;
                }
            }
            else if (ca == 0 && _botDeckActive)
            {
                // two-player modes: our attack (the line, if we didn't say it when deciding on it)
                _lastBotAttacker = attackcard?.Name;
                _ai.OnFourPlayerAttack(attackcard?.Name, ld == 0 ? null : defendcard?.Name,
                    ld == 0 ? DirectTargetName() : EnemyOwnerName(defendcard), ld == 0);
            }
            else if (ld == 0 && ca == 1)
                _lastDirectAttackerOnBot = attackcard?.Name;   // for the line if this knocks us out
            _ai.OnAttack();

            if (ld == 0 && ca != 0 && (!_duel.IsFourPlayer || cd == 0))
            {
                _ai.OnDirectAttack(attackcard);
            }
        }

        private void OnBattle(BinaryReader packet)
        {
            _duel.ClearUnderAttack();
            _duel.ClearCurrentAttack();
        }

        private void OnAttackDisabled(BinaryReader packet)
        {
            _duel.ClearUnderAttack();
            _duel.ClearCurrentAttack();
        }

        private void OnPosChange(BinaryReader packet)
        {
            packet.ReadInt32(); // card id
            int pc = GetSide(packet.ReadByte());
            int pl = packet.ReadByte();
            int ps = packet.ReadSByte();
            int pp = packet.ReadSByte();
            int cp = packet.ReadSByte();
            ClientCard card = _duel.GetCard(pc, (CardLocation)pl, ps);
            if (card != null)
            {
                card.Position = cp;
                if ((pp & (int) CardPosition.FaceUp) > 0 && (cp & (int) CardPosition.FaceDown) > 0)
                {
                    card.ClearEquipRelations();
                    card.ClearCardTargets();
                }
                if (_debug)
                    Logger.WriteLine("(" + (card.Name ?? "UnKnowCard") + " change position to " + (CardPosition)cp + ")");
                _ai.OnPosChange(card, pp, cp);
            }
        }

        private void OnChaining(BinaryReader packet)
        {
            int cardId = packet.ReadInt32();
            int pcc = GetSide(packet.ReadByte());
            int pcl = packet.ReadByte();
            int pcs = packet.ReadSByte();
            int subs = packet.ReadSByte();
            ClientCard card = _duel.GetCard(pcc, pcl, pcs, subs);
            if (card.Id == 0)
                card.SetId(cardId);
            int cc = _duel.View(GetSide(packet.ReadByte()));  // four players: a teammate's chain is friendly
            packet.ReadInt16(); // trigger location + trigger sequence
            int desc = packet.ReadInt32();
            if (_debug)
                if (card != null) Logger.WriteLine("(" + cc.ToString() + " 's " + (card.Name ?? "UnKnowCard") + " activate effect from " + (CardLocation)pcl + ")");
            _duel.LastChainLocation = (CardLocation)pcl;
            if (_ownChainKind >= 0)
            {
                // Bot Theater: our activation's line
                _ai.OnOwnActivation(card, _ownChainKind, (CardLocation)pcl, _chainAnswersOpponent);
                _ownChainKind = -1;
                _chainAnswersOpponent = false;
            }
            _ai.OnChaining(card, cc);
            //_duel.ChainTargets.Clear();
            _duel.ChainTargetOnly.Clear();
            _duel.LastSummonPlayer = -1;
            _duel.CurrentChain.Add(card);
            _duel.CurrentChainInfo.Add(new ChainInfo(card, cc, desc));
            _duel.LastChainPlayer = cc;

        }

        private void OnChained(BinaryReader packet)
        {
            _ai.OnActivationMade(_duel.CurrentChain.Count);
        }

        // Bot Theater: what kind of activation our next chain link is (the game's HINT_BOT_CHAIN,
        // just before it; -1 none), and whether it answers an opponent (AnswersOpponent).
        private int _ownChainKind = -1;
        private bool _chainAnswersOpponent;

        // Bot Theater, Speed Square: the effects (their places in the list of the idle, battle or
        // chain prompt that follows) that only summon and could only be activated thanks to the
        // full-field rule with no zone at all, so everything they summon would go to the GY
        // (the game's HINT_BOT_FUTILE). We never activate those.
        private readonly HashSet<int> _futile = new HashSet<int>();

        // Bot Theater: the categories of the effects in the list of the idle, battle or chain prompt
        // that follows, by their places in it (the game's HINT_BOT_STATS): Duel.ActivateStats* flags.
        private readonly Dictionary<int, int> _effectStats = new Dictionary<int, int>();

        private void NoteActivateStats(int index, ClientCard card, int desc)
        {
            int flags;
            if (card != null && _effectStats.TryGetValue(index, out flags))
                _duel.SetActivateStats(card, desc, flags);
        }

        // Bot Theater: whether a chain link we add now answers an opponent: the link before it is
        // theirs, or with no chain the moment is just after their summon or their attack
        // (othersTiming: the game's timing hint for the other players).
        private bool AnswersOpponent(int othersTiming)
        {
            if (_duel.CurrentChain.Count > 0)
                return _duel.LastChainPlayer == 1;
            const int summonTimings = 0x40 | 0x80 | 0x100;     // TIMING_SUMMON, TIMING_SPSUMMON, TIMING_FLIPSUMMON
            const int attackTiming = 0x1000;                    // TIMING_ATTACK
            if (_duel.LastSummonPlayer == 1 && (othersTiming & summonTimings) != 0)
                return true;
            return _duel.Player == 1 && (othersTiming & attackTiming) != 0;
        }

        private void OnChainSolving(BinaryReader packet)
        {
            int chainIndex = packet.ReadByte();
            _duel.SolvingChainIndex = chainIndex;
        }

        private void OnChainNegated(BinaryReader packet)
        {
            int chainIndex = packet.ReadByte();
            _duel.NegatedChainIndexList.Add(chainIndex);
        }

        private void OnChainDisabled(BinaryReader packet)
        {
            int chainIndex = packet.ReadByte();
            _duel.NegatedChainIndexList.Add(chainIndex);
        }

        private void OnChainSolved(BinaryReader packet)
        {
            int chainIndex = packet.ReadByte();
            _ai.OnChainSolved(chainIndex);
        }

        private void OnChainEnd(BinaryReader packet)
        {
            _ai.OnChainEnd();
            _duel.LastChainPlayer = -1;
            _duel.LastChainLocation = 0;
            _duel.CurrentChain.Clear();
            _duel.CurrentChainInfo.Clear();
            _duel.ChainTargets.Clear();
            _duel.LastChainTargets.Clear();
            _duel.ChainTargetOnly.Clear();
            _duel.SolvingChainIndex = 0;
            _duel.NegatedChainIndexList.Clear();
            _duel.SummoningCards.Clear();
        }

        private void OnCardSorting(BinaryReader packet)
        {
            /*int player =*/ GetLocalPlayer(packet.ReadByte());
            IList<ClientCard> originalCards = new List<ClientCard>();
            IList<ClientCard> cards = new List<ClientCard>();
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                int id = packet.ReadInt32();
                int controler = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                ClientCard card;
                if (((int)loc & (int)CardLocation.Overlay) != 0)
                    card = new ClientCard(id, CardLocation.Overlay, -1);
                else
                    card = _duel.GetCard(controler, loc, seq);
                if (card == null) continue;
                if (id != 0)
                    card.SetId(id);
                originalCards.Add(card);
                cards.Add(card);
            }

            IList<ClientCard> selected = _ai.OnCardSorting(cards);
            byte[] result = new byte[count];
            for (int i = 0; i < count; ++i)
            {
                int id = 0;
                for (int j = 0; j < count; ++j)
                {
                    if (selected[j] == null) continue;
                    if (selected[j].Equals(originalCards[i]))
                    {
                        id = j;
                        break;
                    }
                }
                result[i] = (byte)id;
            }

            BinaryWriter reply = GamePacketFactory.Create(CtosMessage.Response);
            reply.Write(result);
            Connection.Send(reply);
        }

        private void OnChainSorting(BinaryReader packet)
        {
            /*BinaryWriter writer =*/ GamePacketFactory.Create(CtosMessage.Response);
            Connection.Send(CtosMessage.Response, -1);
        }

        private void OnUpdateCard(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            int loc = packet.ReadByte();
            int seq = packet.ReadByte();

            packet.ReadInt32(); // ???

            ClientCard card = _duel.GetCard(player, (CardLocation)loc, seq);

            card?.Update(packet, _duel);
        }

        private void OnUpdateData(BinaryReader packet)
        {
            int player = GetSide(packet.ReadByte());
            CardLocation loc = (CardLocation)packet.ReadByte();
            IList<ClientCard> cards = null;
            switch (loc)
            {
                case CardLocation.Hand:
                    cards = _duel.Sides[player].Hand;
                    break;
                case CardLocation.MonsterZone:
                    cards = _duel.Sides[player].MonsterZone;
                    break;
                case CardLocation.SpellZone:
                    cards = _duel.Sides[player].SpellZone;
                    break;
                case CardLocation.Grave:
                    cards = _duel.Sides[player].Graveyard;
                    break;
                case CardLocation.Removed:
                    cards = _duel.Sides[player].Banished;
                    break;
                case CardLocation.Deck:
                    cards = _duel.Sides[player].Deck;
                    break;
                case CardLocation.Extra:
                    cards = _duel.Sides[player].ExtraDeck;
                    break;
            }
            if (cards != null)
            {
                foreach (ClientCard card in cards)
                {
                    int len = packet.ReadInt32();
                    long pos = packet.BaseStream.Position;
                    if (len > 8)
                      card.Update(packet, _duel);
                    packet.BaseStream.Position = pos + len - 4;
                }
            }
        }

        private void OnBecomeTarget(BinaryReader packet)
        {
            _duel.LastChainTargets.Clear();
            int currentChainIndex = _duel.SolvingChainIndex > 0
                ? _duel.SolvingChainIndex - 1 // record MSG_BECOME_TARGET during chain solving too 
                : _duel.CurrentChainInfo.Count - 1;
            ChainInfo currentChainInfo = currentChainIndex >= 0 && currentChainIndex < _duel.CurrentChainInfo.Count
                ? _duel.CurrentChainInfo[currentChainIndex]
                : null;
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                int player = GetSide(packet.ReadByte());
                int loc = packet.ReadByte();
                int seq = packet.ReadByte();
                /*int sseq = */packet.ReadByte();
                ClientCard card = _duel.GetCard(player, (CardLocation)loc, seq);
                if (card == null) continue;
                if (_debug)
                    Logger.WriteLine("(" + (CardLocation)loc + " 's " + (card.Name ?? "UnKnowCard") + " become target)");
                _duel.ChainTargets.Add(card);
                _duel.LastChainTargets.Add(card);
                _duel.ChainTargetOnly.Add(card);
                if (currentChainInfo != null && !currentChainInfo.Targets.Contains(card))
                    currentChainInfo.Targets.Add(card);
            }
            if (_duel.SolvingChainIndex == 0)
                _ai.OnActivationTargets(_duel.LastChainTargets);
        }

        private void OnSelectBattleCmd(BinaryReader packet)
        {
            packet.ReadByte(); // player
            _duel.BattlePhase = new BattlePhase();
            BattlePhase battle = _duel.BattlePhase;

            int count = packet.ReadByte();
            _duel.ActivateStats.Clear();
            for (int i = 0; i < count; ++i)
            {
                packet.ReadInt32(); // card id
                int con = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                int desc = packet.ReadInt32();

                ClientCard card = _duel.GetCard(con, loc, seq);
                if (card != null && !_futile.Contains(i))
                {
                    card.ActionIndex[0] = i;
                    battle.ActivableCards.Add(card);
                    battle.ActivableDescs.Add(desc);
                    NoteActivateStats(i, card, desc);
                }
            }
            _futile.Clear();
            _effectStats.Clear();

            count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                packet.ReadInt32(); // card id
                int con = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                int diratt = packet.ReadByte();

                ClientCard card = _duel.GetCard(con, loc, seq);
                if (card != null)
                {
                    card.ActionIndex[1] = i;
                    if (diratt > 0)
                        card.CanDirectAttack = true;
                    else
                        card.CanDirectAttack = false;
                    battle.AttackableCards.Add(card);
                    card.Attacked = false;
                }
            }
            List<ClientCard> monsters = _duel.Fields[0].GetMonsters();
            foreach (ClientCard monster in monsters)
            {
                if (!battle.AttackableCards.Contains(monster))
                    monster.Attacked = true;
            }

            battle.CanMainPhaseTwo = packet.ReadByte() != 0;
            battle.CanEndPhase = packet.ReadByte() != 0;

            BattlePhaseAction battleAction = _ai.OnSelectBattleCmd(battle);
            _chainAnswersOpponent = false;
            if (battleAction.Action == BattlePhaseAction.BattleAction.ToEndPhase)
                SayEndTurnLine();
            if (battleAction.Action == BattlePhaseAction.BattleAction.Activate)
                _lastActivatedCard = battle.ActivableCards.FirstOrDefault(card => card.ActionIndex[0] == battleAction.Index);
            Connection.Send(CtosMessage.Response, battleAction.ToValue());
        }

        private void InternalOnSelectCard(BinaryReader packet,
            Func<IList<ClientCard>, int, int, int, bool, IList<ClientCard>> func, bool isTribute = false)
        {
            packet.ReadByte(); // player
            bool cancelable = packet.ReadByte() != 0;
            int min = packet.ReadByte();
            int max = packet.ReadByte();

            IList<ClientCard> cards = new List<ClientCard>();
            IList<int> candidateIndexes = new List<int>();
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                int id = packet.ReadInt32();
                int player = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                int param = packet.ReadByte();
                ClientCard card;
                if (((int)loc & (int)CardLocation.Overlay) != 0)
                {
                    card = new ClientCard(id, CardLocation.Overlay, -1);
                    CardLocation ownerLoc = loc ^ CardLocation.Overlay;
                    ClientCard ownerCard = _duel.GetCard(player, ownerLoc, seq);
                    if (ownerCard != null)
                        card.OwnTargets.Add(ownerCard);
                }
                else
                {
                    card = _duel.GetCard(player, loc, seq);
                    if (card == null)
                        card = new ClientCard(id, loc, seq);
                }
                card.Controller = _duel.View(player);
                if (card.Id == 0 || card.Location == CardLocation.Deck)
                    card.SetId(id);
                if (isTribute)
                {
                    card.OpParam1 = 1;
                    card.OpParam2 = param;
                }
                cards.Add(card);
                candidateIndexes.Add(i);
            }

            if (_select_hint == 575 && cancelable) // HINTMSG_FIELD_FIRST
            {
                _select_hint = 0;
                Connection.Send(CtosMessage.Response, -1);
                return;
            }

            IList<ClientCard> selected = func(cards, min, max, _select_hint, cancelable);
            _select_hint = 0;

            SendCardSelectionResponse(cards, candidateIndexes, selected, min, max, cancelable, isTribute);
        }

        private void SendCardSelectionResponse(IList<ClientCard> cards, IList<int> candidateIndexes,
            IList<ClientCard> selected, int min, int max, bool cancelable, bool isTribute = false)
        {
            bool validCount = selected != null
                && (isTribute ? _ai.IsValidTributeSelection(selected, min, max) : selected.Count >= min && selected.Count <= max);
            if (selected != null && cancelable && selected.Count == 0)
                validCount = true;

            bool isValid = validCount
                && selected.Distinct().Count() == selected.Count
                && selected.All(card => card != null && cards.Contains(card));
            if (!isValid)
            {
                Logger.WriteErrorLine("Invalid card selection, using a legal fallback.");
                IList<ClientCard> orderedCards = new List<ClientCard>();
                if (selected != null)
                {
                    foreach (ClientCard card in selected)
                    {
                        if (card != null && cards.Contains(card) && !orderedCards.Contains(card))
                            orderedCards.Add(card);
                    }
                }
                foreach (ClientCard card in cards)
                {
                    if (!orderedCards.Contains(card))
                        orderedCards.Add(card);
                }

                if (isTribute)
                {
                    selected = _ai.FindTributeSelection(orderedCards, min, max) ?? new List<ClientCard>();
                }
                else
                {
                    IList<ClientCard> fallback = new List<ClientCard>();
                    foreach (ClientCard card in orderedCards)
                    {
                        if (fallback.Count >= min || fallback.Count >= max)
                            break;
                        fallback.Add(card);
                    }
                    selected = fallback;
                }
            }

            if (selected.Count == 0 && cancelable)
            {
                Connection.Send(CtosMessage.Response, -1);
                return;
            }

            byte[] result = new byte[selected.Count + 1];
            result[0] = (byte)selected.Count;
            for (int i = 0; i < selected.Count; ++i)
            {
                int cardIndex = cards.IndexOf(selected[i]);
                result[i + 1] = (byte)candidateIndexes[cardIndex];
            }

            BinaryWriter reply = GamePacketFactory.Create(CtosMessage.Response);
            reply.Write(result);
            Connection.Send(reply);
        }

        private void OnSelectUnselectCard(BinaryReader packet)
        {
            packet.ReadByte(); // player
            bool finishable = packet.ReadByte() != 0;
            bool cancelable = packet.ReadByte() != 0 || finishable;
            packet.ReadByte(); // min, display only
            packet.ReadByte(); // max, display only

            IList<ClientCard> cards = new List<ClientCard>();
            IList<int> candidateIndexes = new List<int>();
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                int id = packet.ReadInt32();
                int player = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                packet.ReadByte(); // pos
                ClientCard card;
                if (((int)loc & (int)CardLocation.Overlay) != 0)
                    card = new ClientCard(id, CardLocation.Overlay, -1);
                else
                {
                    card = _duel.GetCard(player, loc, seq);
                    if (card == null)
                        card = new ClientCard(id, loc, seq);
                }
                card.Controller = _duel.View(player);
                if (card.Id == 0 || card.Location == CardLocation.Deck)
                    card.SetId(id);
                cards.Add(card);
                candidateIndexes.Add(i);
            }
            int count2 = packet.ReadByte();
            // The second group contains cards that an interactive client may click to undo
            // an earlier selection. The bot only advances through the still-valid first group
            // and does not backtrack here, so these cards are consumed but not exposed to the AI.
            for (int i = 0; i < count2; ++i)
            {
                int id = packet.ReadInt32();
                int player = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                packet.ReadByte(); // pos
                ClientCard card;
                if (((int)loc & (int)CardLocation.Overlay) != 0)
                    card = new ClientCard(id, CardLocation.Overlay, -1);
                else
                    card = _duel.GetCard(player, loc, seq);
                if (card == null) continue;
                if (card.Id == 0 || card.Location == CardLocation.Deck)
                    card.SetId(id);
            }
            // Protocol cancellation abandons the entire selection rather than undoing one card.
            // WindBot never intentionally takes that path; this flag is only useful to the bot
            // as the shared finish response after a card has already been selected.
            if (count2 == 0) cancelable = false;

            // Unlike OnSelectCard, we don't reset _select_hint here.
            // Lua helpers such as SelectSubGroup use this hint message repeatedly for one selection.

            int selectionMin = finishable ? 0 : 1;
            IList<ClientCard> selected = _ai.OnSelectCard(cards, selectionMin, 1, _select_hint, cancelable);
            SendCardSelectionResponse(cards, candidateIndexes, selected, selectionMin, 1, cancelable);
        }

        private void OnSelectCard(BinaryReader packet)
        {
            InternalOnSelectCard(packet, _ai.OnSelectCard);
        }

        private void OnSelectChain(BinaryReader packet)
        {
            // TDOANE's rules engine (kaibapro-core) uses the older layout of this message:
            // one "forced" flag for the whole list, before the hint timings, instead of
            // one per card. Reading the newer layout made the bot read past the end of the
            // message when two or more cards could chain, so it never answered and the
            // duel hung until it timed out.
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            packet.ReadByte(); // specount
            bool forced = packet.ReadByte() != 0;
            int hint1 = packet.ReadInt32(); // hint1
            int hint2 = packet.ReadInt32(); // hint2

            // TODO: use ChainInfo?
            IList<ClientCard> cards = new List<ClientCard>();
            IList<int> descs = new List<int>();
            IList<bool> forces = new List<bool>();

            for (int i = 0; i < count; ++i)
            {
                packet.ReadByte(); // flag

                int id = packet.ReadInt32();
                int con = GetSide(packet.ReadByte());
                int loc = packet.ReadByte();
                int seq = packet.ReadByte();
                int sseq = packet.ReadByte();

                int desc = packet.ReadInt32();
                if (desc == 221) // trigger effect
                {
                    desc = 0;
                }

                ClientCard card = _duel.GetCard(con, loc, seq, sseq);
                if (card.Id == 0)
                    card.SetId(id);

                cards.Add(card);
                descs.Add(desc);
                forces.Add(forced);
            }
            _duel.ActivateStats.Clear();
            for (int i = 0; i < cards.Count; ++i)
                NoteActivateStats(i, cards[i], descs[i]);
            _effectStats.Clear();

            // Speed Square: leave out the effects whose summons would all go to the GY (unless a
            // chain link is forced and there's nothing else).
            List<int> places = new List<int>();
            for (int i = 0; i < cards.Count; ++i)
                if (!_futile.Contains(i))
                    places.Add(i);
            _futile.Clear();
            if (places.Count < cards.Count && !(forced && places.Count == 0))
            {
                if (places.Count == 0)
                {
                    Connection.Send(CtosMessage.Response, -1);
                    return;
                }
                cards = places.Select(k => cards[k]).ToList();
                descs = places.Select(k => descs[k]).ToList();
                forces = places.Select(k => forces[k]).ToList();
            }
            else
            {
                places.Clear();
                for (int i = 0; i < cards.Count; ++i)
                    places.Add(i);
            }

            if (cards.Count == 0)
            {
                Connection.Send(CtosMessage.Response, -1);
                return;
            }

            if (cards.Count == 1 && forces[0])
            {
                PauseBeforeAction();
                _lastActivatedCard = cards[0];
                _chainAnswersOpponent = AnswersOpponent(hint2);
                Connection.Send(CtosMessage.Response, places[0]);
                return;
            }

            int chainResult = _ai.OnSelectChain(cards, descs, forces, hint1 | hint2);
            if (chainResult >= 0 && chainResult < cards.Count)
            {
                _lastActivatedCard = cards[chainResult];
                _chainAnswersOpponent = AnswersOpponent(hint2);
                chainResult = places[chainResult];
            }
            if (chainResult != -1)
                PauseBeforeAction(); // pause only when actually activating something
            Connection.Send(CtosMessage.Response, chainResult);
        }

        private void OnSelectCounter(BinaryReader packet)
        {
            packet.ReadByte(); // player
            int type = packet.ReadInt16();
            int quantity = packet.ReadInt16();

            IList<ClientCard> cards = new List<ClientCard>();
            IList<int> counters = new List<int>();
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                packet.ReadInt32(); // card id
                int player = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation) packet.ReadByte();
                int seq = packet.ReadByte();
                int num = packet.ReadInt16();
                cards.Add(_duel.GetCard(player, loc, seq));
                counters.Add(num);
            }

            IList<int> used = _ai.OnSelectCounter(type, quantity, cards, counters);
            byte[] result = new byte[used.Count * 2];
            for (int i = 0; i < used.Count; ++i)
            {
                result[i * 2] = (byte)(used[i] & 0xff);
                result[i * 2 + 1] = (byte)(used[i] >> 8);
            }
            BinaryWriter reply = GamePacketFactory.Create(CtosMessage.Response);
            reply.Write(result);
            Connection.Send(reply);
        }

        private void OnSelectEffectYn(BinaryReader packet)
        {
            packet.ReadByte(); // player

            int cardId = packet.ReadInt32();
            int player = GetSide(packet.ReadByte());
            CardLocation loc = (CardLocation)packet.ReadByte();
            int seq = packet.ReadByte();
            packet.ReadByte();
            int desc = packet.ReadInt32();

            if (desc == 0 || desc == 221)
            {
                // 0: phase trigger effect
                // 221: trigger effect
                // for compatibility
                desc = -1;
            }

            ClientCard card = _duel.GetCard(player, loc, seq);
            if (card == null)
            {
                Connection.Send(CtosMessage.Response, 0);
                return;
            }
            
            if (card.Id == 0)
                card.SetId(cardId);

            int reply = _ai.OnSelectEffectYn(card, desc) ? (1) : (0);
            if (reply == 1)
                _lastActivatedCard = card;
            Connection.Send(CtosMessage.Response, reply);
        }

        private void OnSelectIdleCmd(BinaryReader packet)
        {
            _duel.ActivateStats.Clear();
            packet.ReadByte(); // player

            _duel.MainPhase = new MainPhase();
            MainPhase main = _duel.MainPhase;
            int count;
            for (int k = 0; k < 5; k++)
            {
                count = packet.ReadByte();
                for (int i = 0; i < count; ++i)
                {
                    packet.ReadInt32(); // card id
                    int con = GetSide(packet.ReadByte());
                    CardLocation loc = (CardLocation)packet.ReadByte();
                    int seq = packet.ReadByte();
                    ClientCard card = _duel.GetCard(con, loc, seq);
                    if (card == null) continue;
                    card.ActionIndex[k] = i;
                    switch (k)
                    {
                        case 0:
                            main.SummonableCards.Add(card);
                            break;
                        case 1:
                            main.SpecialSummonableCards.Add(card);
                            break;
                        case 2:
                            main.ReposableCards.Add(card);
                            break;
                        case 3:
                            main.MonsterSetableCards.Add(card);
                            break;
                        case 4:
                            main.SpellSetableCards.Add(card);
                            break;
                    }
                }
            }
            count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
            {
                packet.ReadInt32(); // card id
                int con = GetSide(packet.ReadByte());
                CardLocation loc = (CardLocation)packet.ReadByte();
                int seq = packet.ReadByte();
                int desc = packet.ReadInt32();

                ClientCard card = _duel.GetCard(con, loc, seq);
                if (card == null || _futile.Contains(i)) continue;
                card.ActionIndex[5] = i;
                if (card.ActionActivateIndex.ContainsKey(desc))
                    card.ActionActivateIndex.Remove(desc);
                card.ActionActivateIndex.Add(desc, i);
                main.ActivableCards.Add(card);
                main.ActivableDescs.Add(desc);
                NoteActivateStats(i, card, desc);
            }
            _futile.Clear();
            _effectStats.Clear();

            main.CanBattlePhase = packet.ReadByte() != 0;
            main.CanEndPhase = packet.ReadByte() != 0;
            packet.ReadByte(); // CanShuffle

            MainPhaseAction mainAction = _ai.OnSelectIdleCmd(main);
            _chainAnswersOpponent = false;
            if (mainAction.Action == MainPhaseAction.MainAction.ToEndPhase)
                SayEndTurnLine();
            if (mainAction.Action == MainPhaseAction.MainAction.Activate)
                _lastActivatedCard = main.ActivableCards.FirstOrDefault(card => card.ActionActivateIndex.Values.Contains(mainAction.Index));
            Connection.Send(CtosMessage.Response, mainAction.ToValue());
        }

        private void OnSelectOption(BinaryReader packet)
        {
            IList<int> options = new List<int>();
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
                options.Add(packet.ReadInt32());
            if (_duel.IsFourPlayer && options.Count > 0 && options.All(IsOpponentChoice))
            {
                Connection.Send(CtosMessage.Response, ChooseOpponent(options));
                return;
            }
            Connection.Send(CtosMessage.Response, _ai.OnSelectOption(options));
        }

        // Bot Theater, four players: the engine asks which opponent a direct attack is aimed at
        // (system strings 1690-1693, "Attack Player N directly") or which opponent an effect is
        // aimed at (1694-1697, "Player N is the opponent for this effect"); N is the seat.
        // Three-a-side (six seats): 1700-1705 and 1706-1711.
        private static bool IsOpponentChoice(int option)
        {
            return (option >= 1690 && option <= 1697) || (option >= 1700 && option <= 1711);
        }

        private static bool IsDirectAttackChoice(int option)
        {
            return (option >= 1690 && option <= 1693) || (option >= 1700 && option <= 1705);
        }

        // The side of the seat an opponent choice names.
        private int OptionSide(int option)
        {
            return option >= 1700 ? GetSide((option - 1700) % 6) : GetSide((option - 1690) % 4);
        }

        // Direct attacks and damage go to the opponent with the least LP, to knock them out;
        // anything else (destroying, banishing...) to the opponent with the most on their field.
        private int ChooseOpponent(IList<int> options)
        {
            if (IsDirectAttackChoice(options[0]) && _plannedDirectSide > 0)
            {
                // a direct attack: the opponent we chose (and named) when we decided to attack
                int planned = _plannedDirectSide;
                _plannedDirectSide = -1;
                for (int i = 0; i < options.Count; ++i)
                    if (OptionSide(options[i]) == planned)
                        return i;
            }
            bool damage = IsDirectAttackChoice(options[0]) || IsDamageCard(_lastActivatedCard);
            int best = 0;
            long bestScore = long.MinValue;
            for (int i = 0; i < options.Count; ++i)
            {
                ClientField field = _duel.Sides[OptionSide(options[i])];
                long lowLp = -(long)field.LifePoints;
                long score = damage ? lowLp : FieldStrength(field) * 100000L + lowLp;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            Logger.DebugWriteLine("Four players: chose option " + options[best] + " (" + (damage ? "fewest LP" : "strongest field")
                + ") for " + (_lastActivatedCard?.Name ?? "an attack"));
            return best;
        }

        private static bool IsDamageCard(ClientCard card)
        {
            string text = card?.Data?.Description;
            if (string.IsNullOrEmpty(text))
                return false;
            return text.IndexOf("inflict", StringComparison.OrdinalIgnoreCase) >= 0
                && text.IndexOf("damage", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // How much an opponent has on the field: face-up monsters' ATK, plus some for each card.
        private static int FieldStrength(ClientField field)
        {
            int strength = 0;
            foreach (ClientCard card in field.GetMonsters())
                strength += 1000 + (card.IsFaceup() ? Math.Max(0, card.Attack) : 0);
            foreach (ClientCard card in field.GetSpells())
                strength += 500;
            return strength;
        }

        private void InternalOnSelectPlace(BinaryReader packet, Func<int, int, uint, uint> func)
        {
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            uint field = ~packet.ReadUInt32();

            uint selected = func(_select_hint, count, field);
            _select_hint = 0;

            byte[] resp = new byte[Math.Max(1, count) * 3];
            int responseIndex = 0;
            for (int zone = 0; zone < 32 && responseIndex < resp.Length; ++zone)
            {
                if ((selected & (1u << zone)) == 0)
                    continue;

                int sequence = zone & 0xf;
                if (sequence == 7)
                    continue;

                // Low half: the bot's own zones. High half: the opponent's, which with four players
                // is any opponent still in the duel to the engine (it only checks it isn't us).
                int player = zone >> 4;
                resp[responseIndex++] = (byte)_duel.SeatOf(player == 0 ? 0 : _duel.NextOpponentSide());
                if (sequence < 7)
                {
                    resp[responseIndex++] = (byte)CardLocation.MonsterZone;
                    resp[responseIndex++] = (byte)sequence;
                }
                else
                {
                    resp[responseIndex++] = (byte)CardLocation.SpellZone;
                    resp[responseIndex++] = (byte)(sequence - 8);
                }
            }

            BinaryWriter reply = GamePacketFactory.Create(CtosMessage.Response);
            reply.Write(resp);
            Connection.Send(reply);
        }

        private void OnSelectDisfield(BinaryReader packet)
        {
            InternalOnSelectPlace(packet, _ai.OnSelectDisfield);
        }

        private void OnSelectPlace(BinaryReader packet)
        {
            InternalOnSelectPlace(packet, _ai.OnSelectPlace);
        }

        private void OnSelectPosition(BinaryReader packet)
        {
            packet.ReadByte(); // player
            int cardId = packet.ReadInt32();
            int pos = packet.ReadByte();
            if (pos == 0x1 || pos == 0x2 || pos == 0x4 || pos == 0x8)
            {
                Connection.Send(CtosMessage.Response, pos);
                return;
            }
            IList<CardPosition> positions = new List<CardPosition>();
            if ((pos & (int)CardPosition.FaceUpAttack) != 0)
                positions.Add(CardPosition.FaceUpAttack);
            if ((pos & (int)CardPosition.FaceDownAttack) != 0)
                positions.Add(CardPosition.FaceDownAttack);
            if ((pos & (int)CardPosition.FaceUpDefence) != 0)
                positions.Add(CardPosition.FaceUpDefence);
            if ((pos & (int)CardPosition.FaceDownDefence) != 0)
                positions.Add(CardPosition.FaceDownDefence);
            Connection.Send(CtosMessage.Response, (int)_ai.OnSelectPosition(cardId, positions));
        }

        private void OnSelectSum(BinaryReader packet)
        {
            bool exactEqual = packet.ReadByte() == 0;
            packet.ReadByte(); // player
            int sumval = packet.ReadInt32();
            int min = packet.ReadByte();
            int max = packet.ReadByte();

            if (max <= 0)
                max = 99;
            
            IList<ClientCard> mandatoryCards = new List<ClientCard>();
            IList<ClientCard> cards = new List<ClientCard>();

            for (int j = 0; j < 2; ++j)
            {
                int count = packet.ReadByte();
                for (int i = 0; i < count; ++i)
                {
                    int cardId = packet.ReadInt32();
                    int player = GetSide(packet.ReadByte());
                    CardLocation loc = (CardLocation)packet.ReadByte();
                    int seq = packet.ReadByte();
                    ClientCard card;
                    if (((int)loc & (int)CardLocation.Overlay) != 0)
                    {
                        card = new ClientCard(cardId, CardLocation.Overlay, -1);
                    }
                    else
                    {
                        card = _duel.GetCard(player, loc, seq);
                        if (card == null)
                            card = new ClientCard(cardId, loc, seq);
                    }
                    card.Controller = _duel.View(player);
                    if (cardId != 0 && card.Id != cardId)
                        card.SetId(cardId);
                    card.SelectSeq = i;
                    uint opParam = packet.ReadUInt32();
                    int opParam1 = (int)(opParam & 0xffff);
                    int opParam2 = (int)((opParam >> 16) & 0xffff);
                    if ((opParam2 & 0x8000) != 0)
                    {
                        opParam1 = (int)(opParam & 0x7fffffff);
                        opParam2 = 0;
                    }
                    if (opParam1 == 0)
                    {
                        Logger.WriteErrorLine("Unexpected select sum parameter for card " + cardId
                            + ": OpParam1 is 0 (raw opParam = 0x" + opParam.ToString("X8") + ").");
                    }
                    if (opParam2 > 0 && opParam1 > opParam2)
                    {
                        card.OpParam1 = opParam2;
                        card.OpParam2 = opParam1;
                    }
                    else
                    {
                        card.OpParam1 = opParam1;
                        card.OpParam2 = opParam2;
                    }
                    if (j == 0)
                        mandatoryCards.Add(card);
                    else
                        cards.Add(card);
                }
            }

            IList<ClientCard> selected = _ai.OnSelectSum(cards, mandatoryCards, sumval, min, max,
                _select_hint, exactEqual);
            _select_hint = 0;

            byte[] result = new byte[mandatoryCards.Count + selected.Count + 1];
            int index = 0;

            result[index++] = (byte)(mandatoryCards.Count + selected.Count);
            while (index <= mandatoryCards.Count)
            {
                result[index++] = 0;
            }
            int l = 0;
            while (l < selected.Count)
            {
                result[index++] = (byte)selected[l].SelectSeq;
                ++l;
            }

            BinaryWriter reply = GamePacketFactory.Create(CtosMessage.Response);
            reply.Write(result);
            Connection.Send(reply);
        }

        private void OnSelectTribute(BinaryReader packet)
        {
            InternalOnSelectCard(packet, _ai.OnSelectTribute, true);
        }

        private void OnSelectYesNo(BinaryReader packet)
        {
            packet.ReadByte(); // player
            int desc = packet.ReadInt32();
            int reply;
            if (desc == 30)
                reply = _ai.OnSelectBattleReplay() ? 1 : 0;
            else if (desc == 31)
                reply = _ai.OnSelectBattleDirectAttack() ? 1 : 0;
            else
                reply = _ai.OnSelectYesNo(desc) ? 1 : 0;
            Connection.Send(CtosMessage.Response, reply);
        }

        private void OnAnnounceAttrib(BinaryReader packet)
        {
            IList<CardAttribute> attributes = new List<CardAttribute>();
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            int available = packet.ReadInt32();
            int filter = 0x1;
            for (int i = 0; i < 7; ++i)
            {
                if ((available & filter) != 0)
                    attributes.Add((CardAttribute) filter);
                filter <<= 1;
            }
            attributes = _ai.OnAnnounceAttrib(count, attributes);
            int reply = 0;
            for (int i = 0; i < count; ++i)
                reply += (int)attributes[i];
            Connection.Send(CtosMessage.Response, reply);
        }

        private void OnAnnounceCard(BinaryReader packet)
        {
            IList<int> opcodes = new List<int>();
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
                opcodes.Add(packet.ReadInt32());

            IList<int> avail = new List<int>();
            IList<NamedCard> all = NamedCardsManager.GetAllCards();
            foreach (NamedCard card in all)
            {
                if (card.HasType(CardType.Token) || NamedCard.IsAltartAlias(card.Id, card.Alias)) continue;
                Stack<int> stack = new Stack<int>();
                for (int i = 0; i < opcodes.Count; i++)
                {
                    switch (opcodes[i])
                    {
                        case Opcodes.OPCODE_ADD:
                            if (stack.Count >= 2)
                            {
                                int rhs = stack.Pop();
                                int lhs = stack.Pop();
                                stack.Push(lhs + rhs);
                            }
                            break;
                        case Opcodes.OPCODE_SUB:
                            if (stack.Count >= 2)
                            {
                                int rhs = stack.Pop();
                                int lhs = stack.Pop();
                                stack.Push(lhs - rhs);
                            }
                            break;
                        case Opcodes.OPCODE_MUL:
                            if (stack.Count >= 2)
                            {
                                int rhs = stack.Pop();
                                int lhs = stack.Pop();
                                stack.Push(lhs * rhs);
                            }
                            break;
                        case Opcodes.OPCODE_DIV:
                            if (stack.Count >= 2)
                            {
                                int rhs = stack.Pop();
                                int lhs = stack.Pop();
                                stack.Push(lhs / rhs);
                            }
                            break;
                        case Opcodes.OPCODE_AND:
                            if (stack.Count >= 2)
                            {
                                int rhs = stack.Pop();
                                int lhs = stack.Pop();
                                bool b0 = rhs != 0;
                                bool b1 = lhs != 0;
                                if (b0 && b1)
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        case Opcodes.OPCODE_OR:
                            if (stack.Count >= 2)
                            {
                                int rhs = stack.Pop();
                                int lhs = stack.Pop();
                                bool b0 = rhs != 0;
                                bool b1 = lhs != 0;
                                if (b0 || b1)
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        case Opcodes.OPCODE_NEG:
                            if (stack.Count >= 1)
                            {
                                int rhs = stack.Pop();
                                stack.Push(-rhs);
                            }
                            break;
                        case Opcodes.OPCODE_NOT:
                            if (stack.Count >= 1)
                            {
                                int rhs = stack.Pop();
                                bool b0 = rhs != 0;
                                if (b0)
                                    stack.Push(0);
                                else
                                    stack.Push(1);
                            }
                            break;
                        case Opcodes.OPCODE_ISCODE:
                            if (stack.Count >= 1)
                            {
                                int code = stack.Pop();
                                bool b0 = code == card.Id;
                                if (b0)
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        case Opcodes.OPCODE_ISSETCARD:
                            if (stack.Count >= 1)
                            {
                                if (card.HasSetcode(stack.Pop()))
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        case Opcodes.OPCODE_ISTYPE:
                            if (stack.Count >= 1)
                            {
                                if ((stack.Pop() & card.Type) > 0)
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        case Opcodes.OPCODE_ISRACE:
                            if (stack.Count >= 1)
                            {
                                if ((stack.Pop() & card.Race) > 0)
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        case Opcodes.OPCODE_ISATTRIBUTE:
                            if (stack.Count >= 1)
                            {
                                if ((stack.Pop() & card.Attribute) > 0)
                                    stack.Push(1);
                                else
                                    stack.Push(0);
                            }
                            break;
                        default:
                            stack.Push(opcodes[i]);
                            break;
                    }
                }
                if (stack.Count == 1 && stack.Pop() != 0)
                    avail.Add(card.Id);
            }
            if (avail.Count == 0)
                throw new Exception("No avail card found for announce!");
            Connection.Send(CtosMessage.Response, _ai.OnAnnounceCard(avail));
        }

        private void OnAnnounceNumber(BinaryReader packet)
        {
            IList<int> numbers = new List<int>();
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++i)
                numbers.Add(packet.ReadInt32());
            Connection.Send(CtosMessage.Response, _ai.OnAnnounceNumber(numbers));
        }

        private void OnAnnounceRace(BinaryReader packet)
        {
            IList<CardRace> races = new List<CardRace>();
            packet.ReadByte(); // player
            int count = packet.ReadByte();
            int available = packet.ReadInt32();
            int filter = 0x1;
            for (int i = 0; i < 26; ++i)
            {
                if ((available & filter) != 0)
                    races.Add((CardRace)filter);
                filter <<= 1;
            }
            races = _ai.OnAnnounceRace(count, races);
            int reply = 0;
            for (int i = 0; i < count; ++i)
                reply += (int)races[i];
            Connection.Send(CtosMessage.Response, reply);
        }

        private void OnRockPaperScissors(BinaryReader packet)
        {
            packet.ReadByte(); // player
            int result;
            if (_hand > 0)
                result = _hand;
            else
                result = _ai.OnRockPaperScissors();
            Connection.Send(CtosMessage.Response, result);
        }

        private void OnEquip(BinaryReader packet)
        {
            int equipCardControler = GetSide(packet.ReadByte());
            int equipCardLocation = packet.ReadByte();
            int equipCardSequence = packet.ReadSByte();
            packet.ReadByte();
            int targetCardControler = GetSide(packet.ReadByte());
            int targetCardLocation = packet.ReadByte();
            int targetCardSequence = packet.ReadSByte();
            packet.ReadByte();
            ClientCard equipCard = _duel.GetCard(equipCardControler, (CardLocation)equipCardLocation, equipCardSequence);
            ClientCard targetCard = _duel.GetCard(targetCardControler, (CardLocation)targetCardLocation, targetCardSequence);
            if (equipCard == null || targetCard == null) return;
            equipCard.SetEquipTarget(targetCard);
            _ai.OnEquipped(equipCard, targetCard, _duel.SolvingChainIndex);   // Bot Theater: equip lines
        }

        private void OnUnEquip(BinaryReader packet)
        {
            int equipCardControler = GetSide(packet.ReadByte());
            int equipCardLocation = packet.ReadByte();
            int equipCardSequence = packet.ReadSByte();
            packet.ReadByte();
            ClientCard equipCard = _duel.GetCard(equipCardControler, (CardLocation)equipCardLocation, equipCardSequence);
            if (equipCard == null) return;
            equipCard.SetEquipTarget(null);
        }

        private void OnCardTarget(BinaryReader packet)
        {
            int ownerCardControler = GetSide(packet.ReadByte());
            int ownerCardLocation = packet.ReadByte();
            int ownerCardSequence = packet.ReadSByte();
            packet.ReadByte();
            int targetCardControler = GetSide(packet.ReadByte());
            int targetCardLocation = packet.ReadByte();
            int targetCardSequence = packet.ReadSByte();
            packet.ReadByte();
            ClientCard ownerCard = _duel.GetCard(ownerCardControler, (CardLocation)ownerCardLocation, ownerCardSequence);
            ClientCard targetCard = _duel.GetCard(targetCardControler, (CardLocation)targetCardLocation, targetCardSequence);
            if (ownerCard == null || targetCard == null) return;
            ownerCard.AddCardTarget(targetCard);
        }

        private void OnCancelTarget(BinaryReader packet)
        {
            int ownerCardControler = GetSide(packet.ReadByte());
            int ownerCardLocation = packet.ReadByte();
            int ownerCardSequence = packet.ReadSByte();
            packet.ReadByte();
            int targetCardControler = GetSide(packet.ReadByte());
            int targetCardLocation = packet.ReadByte();
            int targetCardSequence = packet.ReadSByte();
            packet.ReadByte();
            ClientCard ownerCard = _duel.GetCard(ownerCardControler, (CardLocation)ownerCardLocation, ownerCardSequence);
            ClientCard targetCard = _duel.GetCard(targetCardControler, (CardLocation)targetCardLocation, targetCardSequence);
            if (ownerCard == null || targetCard == null) return;
            ownerCard.RemoveCardTarget(targetCard);
        }

        private void OnSummoning(BinaryReader packet)
        {
            InternalOnSummoning(packet);
            _ai.OnSummoning();
        }

        private void OnFlipSummoning(BinaryReader packet)
        {
            InternalOnSummoning(packet);
        }

        private void InternalOnSummoning(BinaryReader packet)
        {
            _duel.LastSummonedCards.Clear();
            int code = packet.ReadInt32();
            int currentControler = GetSide(packet.ReadByte());
            int currentLocation = packet.ReadByte();
            int currentSequence = packet.ReadSByte();
            int currentPosition = packet.ReadSByte();
            ClientCard card = _duel.GetCard(currentControler, (CardLocation)currentLocation, currentSequence);
            _duel.SummoningCards.Add(card);
            _duel.LastSummonPlayer = _duel.View(currentControler);
            if (IsOurSummon(currentControler))
            {
                if (card?.Name != null)
                    _lastBotSummoned = card.Name;
                _ai.OnFourPlayerSummon(card);
            }
        }

        // Bot Theater: whether a monster being summoned on this side is our summon (for the summon
        // line): our side, and in tag duels and five-a-side, while we're the one playing for it;
        // in five-a-side only on our own turn (only the player taking the turn speaks then).
        private bool IsOurSummon(int controller)
        {
            if (controller != 0)
                return false;
            if (_duel.IsFourPlayer)
                return true;
            return _botDeckActive && (!_isFive || _duel.Player == 0);
        }

        private void OnSummoned(BinaryReader packet)
        {
            foreach (ClientCard card in _duel.SummoningCards)
            {
                _duel.LastSummonedCards.Add(card);
            }
            _duel.SummoningCards.Clear();
        }

        private void OnSpSummoning(BinaryReader packet)
        {
            _duel.LastSummonedCards.Clear();
            // Material selection may span multiple SelectUnselect messages; summon start is the first reliable
            // signal that the complete material selection is done and the AI can clean up its internal state.
            _ai.CleanSelectMaterials();
            int code = packet.ReadInt32();
            int currentControler = GetSide(packet.ReadByte());
            int currentLocation = packet.ReadByte();
            int currentSequence = packet.ReadSByte();
            int currentPosition = packet.ReadSByte();
            ClientCard card = _duel.GetCard(currentControler, (CardLocation)currentLocation, currentSequence);
            _duel.SummoningCards.Add(card);
            _duel.LastSummonPlayer = _duel.View(currentControler);
            if (IsOurSummon(currentControler))
            {
                if (card?.Name != null)
                    _lastBotSummoned = card.Name;
                _ai.OnFourPlayerSummon(card);
            }
            _ai.OnSpSummoning();
        }

        private void OnSpSummoned(BinaryReader packet)
        {
            foreach (ClientCard card in _duel.SummoningCards)
            {
                card.IsSpecialSummoned = true;
                _duel.LastSummonedCards.Add(card);
            }
            _ai.OnSpSummoned();
            _duel.SummoningCards.Clear();
        }

        private void OnConfirmCards(BinaryReader packet)
        {
            // TDOANE's rules engine sends the older layout, without the skip_panel byte.
            /*int playerid = */packet.ReadByte();
            int count = packet.ReadByte();
            for (int i = 0; i < count; ++ i)
            {
                int cardId = packet.ReadInt32();
                int player = GetSide(packet.ReadByte());
                int loc = packet.ReadByte();
                int seq = packet.ReadByte();
                ClientCard card = _duel.GetCard(player, (CardLocation)loc, seq);
                if (cardId > 0) card.SetId(cardId);
                if (_debug)
                    Logger.WriteLine("(Confirm " + player.ToString() + "'s " + (CardLocation)loc + " card: " + (card.Name ?? "UnKnowCard") + ")");
            }
        }

        /// <summary>
        /// Handles PlayerHint message. Protocol: player(buffer8), hintType(buffer8), description(buffer32).
        /// hintType values: PlayerHintType (e.g. PHINT_DESC_ADD=6, PHINT_DESC_REMOVE=7).
        /// </summary>
        private void OnPlayerHint(BinaryReader packet)
        {
            int side = GetSide(packet.ReadByte());
            int player = _duel.View(side);
            int hintType = packet.ReadByte();
            int description = packet.ReadInt32();
            if (_duel.IsFourPlayer && side > 0 && side < _duel.SeatCount)
            {
                // Four players: the combined opponent is rebuilt from each opponent's own hints.
                if (hintType == (int)PlayerHintType.DescAdd)
                    _duel.Sides[side].HintDescriptions.Add(description);
                else if (hintType == (int)PlayerHintType.DescRemove)
                    _duel.Sides[side].HintDescriptions.Remove(description);
            }
            Logger.DebugWriteLine("PlayerHint received: player=" + player + ", hintType=" + hintType + " (" + (PlayerHintType)hintType + "), description=" + description);
            if (_duel.IsTeammate(side))
                return;  // a teammate's own restrictions aren't ours
            _ai.OnPlayerHint(player, hintType, description);
        }
    }
}
