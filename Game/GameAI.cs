using System.Linq;
using System.Collections.Generic;
using System.Threading;
using WindBot.Game.AI;
using YGOSharp.OCGWrapper;
using YGOSharp.OCGWrapper.Enums;

namespace WindBot.Game
{
    public class GameAI
    {
        public GameClient Game { get; private set; }
        public Duel Duel { get; private set; }
        public Executor Executor { get; set; }

        /// <summary>
        /// Bot Theater: false in a tag duel while this bot's teammate is the one playing for
        /// their side. Every bot on a side sees the same duel messages, so lines that react to
        /// them (a new turn, being attacked directly) only come from the teammate who's playing.
        /// </summary>
        public bool IsActiveTeammate { get; set; }

        /// <summary>
        /// Bot Theater: in tag duels, whether this bot is on the same side of the screen as the
        /// opponent who's playing now (it says the "attacked directly" lines). Always true in
        /// single duels.
        /// </summary>
        public bool FacesPlayingOpponent { get; set; }

        /// <summary>
        /// Bot Theater: true in a split-zone tag duel (WINDBOT_SPLIT_ZONES=1). A teammate then
        /// only attacks with, and uses the Ignition Effects of, cards in its own section of the
        /// field: the left one for its team's first player, the right one for the second, plus
        /// the shared middle zones and Field Zone.
        /// </summary>
        public bool SplitZones { get; set; }

        /// <summary>
        /// Bot Theater: whether this bot's section is the left one (it's its team's first player).
        /// </summary>
        public bool LeftSection { get; set; }

        /// <summary>
        /// Bot Theater, five-a-side: our column (0-4 from our own left), or -1 in any other duel.
        /// Our section is then just that column (with the Extra Monster Zone in it, for columns
        /// 1 and 3), and our monsters may only attack the opponents' monsters straight across.
        /// </summary>
        public int OwnColumn { get; set; } = -1;

        /// <summary>Bot Theater: true in a five-a-side duel (see OwnColumn).</summary>
        public bool FiveColumns { get { return OwnColumn >= 0; } }

        /// <summary>
        /// Bot Theater, five-a-side: the column (0-4, from its controller's own left) of a card in
        /// a Monster Zone (the Extra Monster Zones are in columns 1 and 3) or Spell/Trap Zone.
        /// </summary>
        public static int ColumnOf(ClientCard card)
        {
            if (card.Location == CardLocation.MonsterZone && card.Sequence >= 5)
                return card.Sequence == 5 ? 1 : 3;
            return card.Sequence;
        }

        /// <summary>
        /// Bot Theater, five-a-side: whether our monster (null: one still to come, in our own
        /// column) may attack this opponent's monster, which has to be straight across from it.
        /// Always true in any other duel.
        /// </summary>
        public bool FacesAcross(ClientCard ours, ClientCard theirs)
        {
            if (!FiveColumns || theirs == null)
                return true;
            int column = ours != null ? ColumnOf(ours) : OwnColumn;
            return 4 - ColumnOf(theirs) == column;
        }

        /// <summary>
        /// Bot Theater, Speed Square (SPEED_SQUARE.md in the game's repository): four players on
        /// the 7x7 field. A monster in Main Monster Zone 1, 2 or 3 may only attack the player its
        /// zone faces (their monsters, wherever they are, or them directly when they have none):
        /// zone 1 the next player (side 1), zone 2 the one across (side 2), zone 3 the one before
        /// (side 3); one in an Extra Monster Zone may attack any of them.
        /// </summary>
        public bool SpeedSquare { get { return Duel.IsFourPlayer && Duel.IsSpeedSquare; } }

        /// <summary>
        /// Speed Square: the side (1-3) our monster may attack, or -1 for any (an Extra Monster
        /// Zone, a monster still to come (null), or any other duel).
        /// </summary>
        public int FacedSide(ClientCard ours)
        {
            if (!SpeedSquare || ours == null || ours.Location != CardLocation.MonsterZone)
                return -1;
            return (ours.Sequence >= 1 && ours.Sequence <= 3) ? ours.Sequence : -1;
        }

        /// <summary>
        /// Speed Square: the side (1-3) an opponent's monster may attack, or -1 for any (an Extra
        /// Monster Zone, or any other duel).
        /// </summary>
        public int TargetSideOf(ClientCard theirs)
        {
            if (!SpeedSquare || theirs == null || theirs.Location != CardLocation.MonsterZone)
                return -1;
            int side = Duel.SideOfMonster(theirs);
            if (side < 0 || theirs.Sequence < 1 || theirs.Sequence > 3)
                return -1;
            return (side + theirs.Sequence) % 4;
        }

        /// <summary>
        /// Whether our monster (null: one still to come) may attack this opponent's monster:
        /// five-a-side, only straight across; Speed Square, only the player its zone faces.
        /// </summary>
        public bool CanAttackTarget(ClientCard ours, ClientCard theirs)
        {
            if (SpeedSquare)
            {
                int faced = FacedSide(ours);
                return faced < 0 || theirs == null || Duel.SideOfMonster(theirs) == faced;
            }
            return FacesAcross(ours, theirs);
        }

        /// <summary>
        /// Whether this opponent's monster may attack our monster (null: one still to come):
        /// five-a-side, only straight across; Speed Square, only if its zone faces us (wherever
        /// our monster is).
        /// </summary>
        public bool CanBeAttackedBy(ClientCard ours, ClientCard theirs)
        {
            if (SpeedSquare)
            {
                int target = TargetSideOf(theirs);
                return target < 0 || target == 0;
            }
            return FacesAcross(ours, theirs);
        }

        /// <summary>
        /// Speed Square: whether our monster (null: one still to come) may attack an opponent
        /// directly now, ignoring the given monsters (ones a planned attack destroys): one it
        /// may attack, still in the duel, with no other monsters.
        /// </summary>
        public bool OpenToDirectAttack(ClientCard ours, ICollection<ClientCard> gone)
        {
            int faced = FacedSide(ours);
            for (int side = 1; side < Duel.SeatCount; ++side)
            {
                if ((faced >= 0 && side != faced) || Duel.SideOut[side] || !Duel.IsOpponent(side))
                    continue;
                if (Duel.IsThreeASide)
                {
                    // three-a-side: a player whose three Monster Zones are empty, whoever's monsters
                    // would be in them
                    if (Duel.ThreeZonesEmpty(side, gone))
                        return true;
                    continue;
                }
                ClientCard[] zones = Duel.Sides[side].MonsterZone;
                bool empty = true;
                if (zones != null)
                    foreach (ClientCard m in zones)
                        if (m != null && (gone == null || !gone.Contains(m)))
                            empty = false;
                if (empty)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Bot Theater: whether this card of ours is in our own section (or a shared zone), so we
        /// can attack with it, change its position and use its Ignition Effects on our turn. Always true outside
        /// split-zone tag duels, and for cards that aren't in a Monster or Spell/Trap Zone.
        /// </summary>
        public bool InOwnSection(ClientCard card)
        {
            if (!SplitZones || card == null || card.Controller != 0)
                return true;
            int seq = card.Sequence;
            if (FiveColumns)
            {
                // five-a-side: our column, its Extra Monster Zone, the shared Field Zone, and at
                // either end the older rules' Pendulum Zone
                if (card.Location == CardLocation.MonsterZone)
                    return seq == OwnColumn || (seq == 5 && OwnColumn == 1) || (seq == 6 && OwnColumn == 3);
                if (card.Location == CardLocation.SpellZone)
                    return seq == OwnColumn || seq == 5 || (seq == 6 && OwnColumn == 0) || (seq == 7 && OwnColumn == 4);
                return true;
            }
            if (card.Location == CardLocation.MonsterZone)
            {
                // Main Monster Zones 0-4 (2 is shared), Extra Monster Zones 5 (left) and 6 (right)
                return seq == 2 || (LeftSection ? seq < 2 || seq == 5 : seq > 2 && seq < 5 || seq == 6);
            }
            if (card.Location == CardLocation.SpellZone)
            {
                // Spell/Trap Zones 0-4 (2 is shared), Field Zone 5 (shared), older Pendulum Zones 6 and 7
                return seq == 2 || seq == 5 || (LeftSection ? seq < 2 || seq == 6 : seq > 2 && seq < 5 || seq == 7);
            }
            return true;
        }

        private Dialogs _dialogs;

        // record activated count to prevent infinite actions
        private Dictionary<int, int> _activatedCards;

        private bool _selectingPendulumSummon;

        private ClientCard _pendingAttacker;
        private ClientCard _pendingAttackTarget;
        private ISet<ClientCard> _attackersWithInvalidPreselectedTarget = new HashSet<ClientCard>();

        public GameAI(GameClient game, Duel duel)
        {
            Game = game;
            Duel = duel;

            _dialogs = new Dialogs(game);
            _activatedCards = new Dictionary<int, int>();
            IsActiveTeammate = true;
            FacesPlayingOpponent = true;
        }

        private void CheckSurrender()
        {
            foreach (CardExecutor exec in Executor.Executors)
            {
                if (exec.Type == ExecutorType.Surrender && exec.Func())
                {
                    _dialogs.SendSurrender();
                    Game.Surrender();
                }
            }
        }

        /// <summary>
        /// Called when the AI got the error message.
        /// </summary>
        public void OnRetry()
        {
            _dialogs.SendSorry();
        }

        public void OnDeckError(string card)
        {
            _dialogs.SendDeckSorry(card);
            Thread.Sleep(1000);
            _dialogs.SendSurrender();
            Game.Connection.Close();
        }

        /// <summary>
        /// Called when the AI join the game.
        /// </summary>
        public void OnJoinGame()
        {
            _dialogs.SendWelcome();
        }

        /// <summary>
        /// Called when the duel starts.
        /// </summary>
        public void OnStart()
        {
            _dialogs.SendDuelStart();
        }

        /// <summary>
        /// Customized called when the AI do something in a duel.
        /// </summary>
        public void SendCustomChat(int index, params object[] opts)
        {
            _dialogs.SendCustomChat(index, opts);
        }

        /// <summary>
        /// Called when the AI do the rock-paper-scissors.
        /// </summary>
        /// <returns>1 for Scissors, 2 for Rock, 3 for Paper.</returns>
        public int OnRockPaperScissors()
        {
            return Executor.OnRockPaperScissors();
        }

        /// <summary>
        /// Called when the AI won the rock-paper-scissors.
        /// </summary>
        /// <returns>True if the AI should begin first, false otherwise.</returns>
        public bool OnSelectHand()
        {
            return Executor.OnSelectHand();
        }

        /// <summary>
        /// Called when any player draw card.
        /// </summary>
        public void OnDraw(int player)
        {
            Executor.OnDraw(player);
        }

        /// <summary>
        /// Called when it's a new turn.
        /// </summary>
        public void OnNewTurn()
        {
            _summonLineName = null;
            _attackLineName = null;
            _activatedCards.Clear();
            Executor.OnNewTurn();
        }

        /// <summary>
        /// Called when it's a new phase.
        /// </summary>
        public void OnNewPhase()
        {
            _pendingAttacker = null;
            _pendingAttackTarget = null;
            _attackersWithInvalidPreselectedTarget.Clear();
            ClearSelections();
            _selectingPendulumSummon = false;
            _summonLineName = null;
            _attackLineName = null;
            if (Duel.Player == 0 && Duel.Phase == DuelPhase.Draw && IsActiveTeammate)
            {
                _dialogs.SendNewTurn();
            }
            Executor.OnNewPhase();
            CheckSurrender();
        }

        public void OnMove(ClientCard card, int previousControler, int previousLocation, int currentControler, int currentLocation)
        {
            Executor.OnMove(card, previousControler, previousLocation, currentControler, currentLocation);
        }

        /// <summary>
        /// Called when a card's battle position changes without leaving its zone.
        /// </summary>
        public void OnPosChange(ClientCard card, int previousPosition, int currentPosition)
        {
            Executor.OnPosChange(card, previousPosition, currentPosition);
        }

        /// <summary>
        /// Called when an attack has been declared and its battling monsters have been recorded.
        /// </summary>
        public void OnAttack()
        {
            _pendingAttacker = null;
            _pendingAttackTarget = null;
            _attackersWithInvalidPreselectedTarget.Clear();
        }

        /// <summary>
        /// Bot Theater, four-player free-for-all: the bot only says its three kinds of line (see Dialogs).
        /// </summary>
        public void SetFourPlayerChat(bool fourPlayer)
        {
            if (fourPlayer && !_dialogs.FourPlayer)
                _dialogs.UseFourPlayerLines();
            _dialogs.FourPlayer = fourPlayer;
        }

        /// <summary>
        /// Bot Theater: one of our monsters is being summoned (by a card effect too); the summon
        /// line, unless we said it when we chose to summon it.
        /// </summary>
        public void OnFourPlayerSummon(ClientCard card)
        {
            if (card == null)
                return;
            if (_summonLineName != null && card.Name == _summonLineName)
            {
                _summonLineName = null;
                return;
            }
            _dialogs.SendSummon(card.Name);
        }

        // Bot Theater: the monster whose summon line we said when we chose to summon it (so it isn't
        // said again when the summon happens).
        private string _summonLineName;

        private void SayChosenSummon(ClientCard card)
        {
            _dialogs.SendSummon(card.Name);
            _summonLineName = card.Name;
        }

        /// <summary>
        /// Four players: called when we've decided on an attack (defender null for a direct
        /// attack), before the engine hears of it (set by GameBehavior).
        /// </summary>
        public System.Action<ClientCard, ClientCard> FourPlayerAttackDecided;

        /// <summary>
        /// Bot Theater: we've chosen to attack; the "welcome" line (direct attack) or the "attack"
        /// line (attack on a monster), said before the attack comes.
        /// </summary>
        public void SayChosenAttack(string attacker, string target, string targetPlayer, bool direct)
        {
            _dialogs.SendAttackLine(attacker, target, targetPlayer, direct);
            _attackLineName = attacker ?? "";
        }

        /// <summary>
        /// Bot Theater: one of our monsters attacks; its line, unless we said it when we chose
        /// the attack.
        /// </summary>
        public void OnFourPlayerAttack(string attacker, string target, string targetPlayer, bool direct)
        {
            if (_attackLineName != null && (attacker ?? "") == _attackLineName)
            {
                _attackLineName = null;
                return;
            }
            _dialogs.SendAttackLine(attacker, target, targetPlayer, direct);
        }

        // Bot Theater: the monster whose attack line we said when we chose the attack.
        private string _attackLineName;

        // Bot Theater: equip lines (Dialogs "equipspell"). Any Spell or Trap effect of ours that
        // equips says one instead of its usual line, and a monster effect does only when it equips
        // that monster itself to another monster (otherwise it says its monster-effect line). An
        // effect that equips the card itself (an Equip Spell, a Trap or Union equipping itself...)
        // to the monster it targets speaks once the activation is made ({0}: that monster; {1}:
        // the card). Others speak when the card is equipped as the effect resolves ({0}: the
        // monster equipped; {1}: the card equipped to it), monster effects only if it's the
        // monster itself. Which card an effect equips: what its script says (HINT_BOT_EQUIP),
        // or when that's unclear, whether the card's text says "equip this card/monster".
        // The activation waiting for its line: the card, whether it's a monster effect (and a
        // Quick Effect, for its monster-effect line), the first monster it targets, and what
        // the game said it equips (-1: nothing yet).
        private ClientCard _equipCard;
        private bool _equipMonster, _equipQuick;
        private int _equipKind;                 // (for its usual line, if it doesn't equip after all)
        private CardLocation _equipLocation;
        private bool _equipAnswers;
        private ClientCard _equipTarget;
        private int _equipWhich = -1;
        // Effects of ours waiting to equip as they resolve: chain link number -> the card whose
        // effect it is, and whether it's a monster's (then only its own equipping counts).
        private readonly Dictionary<int, KeyValuePair<ClientCard, bool>> _equipAtResolution = new Dictionary<int, KeyValuePair<ClientCard, bool>>();
        private const int EquipSelf = 1, EquipOther = 2, EquipNone = 3;    // HINT_BOT_EQUIP

        private static bool SaysEquipThisCard(ClientCard card)
        {
            string text = card.Data != null ? card.Data.Description : null;
            return text != null && (text.IndexOf("equip this card", System.StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("equip this monster", System.StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // Whether the effect equips the card itself (rather than another card to something).
        private static bool EquipsItself(ClientCard card, int which)
        {
            if (which == EquipSelf)
                return true;
            if (which == EquipOther)
                return false;
            return SaysEquipThisCard(card);
        }

        /// <summary>
        /// Bot Theater: we've activated a card or effect; its line (Dialogs). kind: what the game
        /// says it is (HINT_BOT_CHAIN: 1 a card's activation, 2 from the hand, 4 a Quick Effect);
        /// location: where the card is; answersOpponent: it's in response to an opponent's
        /// activation, summon or attack.
        /// </summary>
        public void OnOwnActivation(ClientCard card, int kind, CardLocation location, bool answersOpponent)
        {
            _equipCard = null;
            _equipTarget = null;
            _equipWhich = -1;
            if (card == null || card.Data == null || string.IsNullOrEmpty(card.Name))
                return;
            bool activation = (kind & 0x1) != 0;
            bool quick = (kind & 0x4) != 0;
            bool equips = (kind & 0x8) != 0;    // the effect equips (8: newer games only)
            bool monster = IsType(card, CardType.Monster);
            if (monster ? !activation && location != CardLocation.SpellZone && equips
                : equips || activation && IsType(card, CardType.Equip))
            {
                // its line once we know what it equips (OnActivationMade): for a monster (not a
                // Pendulum effect, nor a monster that's become a Spell) whether it's itself
                _equipCard = card;
                _equipMonster = monster;
                _equipQuick = quick;
                _equipKind = kind;
                _equipLocation = location;
                _equipAnswers = answersOpponent;
                return;
            }
            SayActivationLine(card, kind, location, answersOpponent);
        }

        // The line of an activation that doesn't equip (see OnOwnActivation).
        private void SayActivationLine(ClientCard card, int kind, CardLocation location, bool answersOpponent)
        {
            bool activation = (kind & 0x1) != 0;
            bool fromHand = (kind & 0x2) != 0;
            bool quick = (kind & 0x4) != 0;
            if (IsType(card, CardType.Monster))
            {
                if (activation)
                    _dialogs.SendSpellTrapLine(card.Name, false);   // a Pendulum Scale
                else if (location != CardLocation.SpellZone)
                    _dialogs.SendMonsterEffectLine(card.Name, quick);   // (not a Pendulum effect, nor a monster that's become a Spell)
                return;
            }
            if (!activation)
                return;     // an effect of a Spell or Trap already face-up
            if (IsType(card, CardType.Field))
                _dialogs.SendFieldSpellLine(card.Name);
            else if (IsType(card, CardType.Counter))
                _dialogs.SendCounterTrapLine(card.Name);
            else if (IsType(card, CardType.QuickPlay) || IsType(card, CardType.Trap))
                _dialogs.SendSpellTrapLine(card.Name, answersOpponent);
            else if (IsType(card, CardType.Ritual))
                _dialogs.SendRitualSpellLine(card.Name);
            else if (fromHand)
                _dialogs.SendSpellTrapLine(card.Name, false);   // a Normal or Continuous Spell
        }

        // The card's type as printed (a Pendulum monster in a Pendulum Zone is still a monster).
        private static bool IsType(ClientCard card, CardType type)
        {
            return (card.Data.Type & (int)type) != 0;
        }

        /// <summary>
        /// Bot Theater: the targets of the activation we've just made (an equip line may name the
        /// monster it targets).
        /// </summary>
        public void OnActivationTargets(IList<ClientCard> targets)
        {
            if (_equipCard == null || _equipTarget != null)
                return;
            _equipTarget = targets.FirstOrDefault(card => card != null && !string.IsNullOrEmpty(card.Name)
                && card.Location == CardLocation.MonsterZone && card.IsFaceup());
        }

        /// <summary>
        /// Bot Theater: what the game says our activation that equips will equip (HINT_BOT_EQUIP:
        /// 1 the card itself, 2 another card, 0 it doesn't say). Comes just before it's made.
        /// </summary>
        public void OnEquipHint(int which)
        {
            if (_equipCard != null)
                _equipWhich = which;
        }

        /// <summary>
        /// Bot Theater: the activation is made (its costs paid and targets chosen); chainIndex: its
        /// chain link number. An activation of ours that equips says its line now or waits for
        /// the resolution (see _equipCard).
        /// </summary>
        public void OnActivationMade(int chainIndex)
        {
            ClientCard card = _equipCard;
            _equipCard = null;
            if (card == null)
                return;
            if (_equipWhich == EquipNone)
            {
                // its script chose an effect that doesn't equip after all (one of several)
                SayActivationLine(card, _equipKind & ~0x8, _equipLocation, _equipAnswers);
                _equipTarget = null;
                return;
            }
            bool itself = EquipsItself(card, _equipWhich);
            if (_equipMonster && !itself)
                _dialogs.SendMonsterEffectLine(card.Name, _equipQuick);
            else if (itself && _equipTarget != null)
                _dialogs.SendEquipSpellLine(card.Name, _equipTarget.Name);
            else if (chainIndex > 0)
                _equipAtResolution[chainIndex] = new KeyValuePair<ClientCard, bool>(card, _equipMonster);
            _equipTarget = null;
        }

        /// <summary>
        /// Bot Theater: a card has been equipped to a monster (as the chain link solvingIndex
        /// resolves; 0 outside a chain). Our effect waiting for it says its equip line.
        /// </summary>
        public void OnEquipped(ClientCard equipCard, ClientCard target, int solvingIndex)
        {
            KeyValuePair<ClientCard, bool> wait;
            if (solvingIndex <= 0 || !_equipAtResolution.TryGetValue(solvingIndex, out wait))
                return;
            if (wait.Value && equipCard != wait.Key)
                return;     // a monster's effect: only the monster itself being equipped counts
            if (equipCard == null || target == null || string.IsNullOrEmpty(equipCard.Name) || string.IsNullOrEmpty(target.Name))
                return;
            _equipAtResolution.Remove(solvingIndex);
            _dialogs.SendEquipSpellLine(equipCard.Name, target.Name);
        }

        /// <summary>Four players: we've been knocked out (byPlayer: by whom).</summary>
        public void SayKnockedOut(string attacker, string self, string byPlayer)
        {
            _dialogs.SendKnockedOut(attacker, self, byPlayer);
        }

        /// <summary>Four players: we've won (lastOpponent: the last player knocked out).</summary>
        public void SayVictory(string monster, string lastOpponent)
        {
            _dialogs.SendVictory(monster, lastOpponent);
        }

        /// <summary>
        /// Two-player and tag duels: the names that go in {2} (and {1} for direct attacks) in the
        /// attack lines: the opponent now playing, and the player now playing on our side.
        /// </summary>
        public void SetChatNames(string opponent, string own)
        {
            _dialogs.OpponentName = opponent;
            _dialogs.OwnName = own;
        }

        // Bot Theater: who {3} is in our lines (our tag partner; null if we have none).
        public void SetPartnerName(string partner)
        {
            _dialogs.PartnerName = partner;
        }

        // Bot Theater: a turn line ("newturn" or "endturn"); otherPlayer: who played the turn
        // before, or who plays next.
        public void SayTurnLine(bool newTurn, string otherPlayer)
        {
            _dialogs.SendTurnLine(newTurn, otherPlayer);
        }

        /// <summary>
        /// Called when the AI got attack directly.
        /// </summary>
        public void OnDirectAttack(ClientCard card)
        {
            if (FacesPlayingOpponent)
                _dialogs.SendOnDirectAttack(card.Name);
            CheckSurrender();
        }

        /// <summary>
        /// Called when a chain is executed.
        /// </summary>
        /// <param name="card">Card who is chained.</param>
        /// <param name="player">Player who is currently chaining.</param>
        public void OnChaining(ClientCard card, int player)
        {
            Executor.OnChaining(player,card);
        }

        public void OnSummoning()
        {
            Executor.OnSummoning();
        }

        public void OnChainSolved(int chainIndex)
        {
            _equipAtResolution.Remove(chainIndex);   // it resolved without equipping
            Executor.OnChainSolved(chainIndex);
        }

        /// <summary>
        /// Called when card is successfully special summoned.
        /// Used on monsters that can only special summoned once per turn.
        /// </summary>
        public void OnSpSummoned()
        {
            Executor.OnSpSummoned();
        }

        public void OnSpSummoning()
        {
            _selectingPendulumSummon = false;
            Executor.OnSpSummoning();
        }
        
        /// <summary>
        /// Called when a chain has been solved.
        /// </summary>
        public void OnChainEnd()
        {
            _equipAtResolution.Clear();
            ClearSelections();
            Executor.OnChainEnd();
            CheckSurrender();
        }

        private void ClearSelections()
        {
            m_selector.Clear();
            m_position.Clear();
            m_selector_pointer = -1;
            m_materialSelector = null;
            m_materialSelectorHint = 0;
            m_place = 0;
            m_option = -1;
            m_number = -1;
            m_announce = 0;
            m_yesno = -1;
            m_attributes.Clear();
            m_races.Clear();
        }

        /// <summary>
        /// Called when a PlayerHint message is received (e.g. effect description add/remove hints).
        /// </summary>
        /// <param name="player">Player index</param>
        /// <param name="hintType">Hint type, see PlayerHintType (DescAdd=6, DescRemove=7)</param>
        /// <param name="description">Effect description id (peffect->description)</param>
        public void OnPlayerHint(int player, int hintType, int description)
        {
            Executor.OnPlayerHint(player, hintType, description);
        }

        /// <summary>
        /// Called when a zone hint is received.
        /// </summary>
        /// <param name="player">Player index.</param>
        /// <param name="zone">Zone data (hinted zones, bit field).</param>
        public void OnHintZone(int player, int zone)
        {
            Executor.OnHintZone(player, zone);
        }

        /// <summary>
        /// Called when receiving annouce
        /// </summary>
        /// <param name="player">Player who announce.</param>
        /// <param name="data">Annouced info.</param>
        public void OnReceivingAnnouce(int player, int data)
        {
            Executor.OnReceivingAnnouce(player, data);
        }

        /// <summary>
        /// Called when the AI has to do something during the battle phase.
        /// </summary>
        /// <param name="battle">Informations about usable cards.</param>
        /// <returns>A new BattlePhaseAction containing the action to do.</returns>
        public BattlePhaseAction OnSelectBattleCmd(BattlePhase battle)
        {
            _pendingAttacker = null;
            _pendingAttackTarget = null;

            foreach (CardExecutor exec in Executor.Executors)
            {
                if (exec.Type == ExecutorType.GoToMainPhase2 && battle.CanMainPhaseTwo && exec.Func()) // check if should enter main phase 2 directly
                {
                    return ToMainPhase2();
                }
                if (exec.Type == ExecutorType.GoToEndPhase && battle.CanEndPhase && exec.Func()) // check if should enter end phase directly
                {
                    return ToEndPhase();
                }
                for (int i = 0; i < battle.ActivableCards.Count; ++i)
                {
                    ClientCard card = battle.ActivableCards[i];
                    if (ShouldExecute(exec, card, ExecutorType.Activate, battle.ActivableDescs[i]))
                    {
                        _dialogs.SendChaining(card.Name);
                        return new BattlePhaseAction(BattlePhaseAction.BattleAction.Activate, card.ActionIndex);
                    }
                }
            }

            // Sort the attackers and defenders, make monster with higher battle power go first.
            List<ClientCard> attackers = battle.AttackableCards
                .Where(card => !_attackersWithInvalidPreselectedTarget.Contains(card))
                .ToList();
            attackers.Sort(CardContainer.CompareCardAttackPower);
            attackers.Reverse();

            List<ClientCard> defenders = new List<ClientCard>(Duel.Fields[1].GetMonsters());
            defenders.Sort(CardContainer.CompareDefensePower);
            defenders.Reverse();

            if (attackers.Count > 0)
            { // bad indent, just to reduce the diff

            // Let executor decide which card should attack first.
            ClientCard selected = Executor.OnSelectAttacker(attackers, defenders);
            if (selected != null && attackers.Contains(selected))
            {
                attackers.Remove(selected);
                attackers.Insert(0, selected);
            }

            // Check for the executor.
            BattlePhaseAction result = Executor.OnBattle(attackers, defenders);
            if (result != null)
                return result;

            if (defenders.Count == 0 && !FiveColumns)
            {
                // Attack with the monster with the lowest attack first
                ClientCard attacker = attackers[attackers.Count - 1];
                return Attack(attacker, null);
            }
            else
            {
                for (int k = 0; k < attackers.Count; ++k)
                {
                    ClientCard attacker = attackers[k];
                    attacker.IsLastAttacker = (k == attackers.Count - 1);
                    // five-a-side: only the monsters straight across from this attacker;
                    // Speed Square: only those of the player its zone faces
                    IList<ClientCard> targets = (FiveColumns || SpeedSquare)
                        ? defenders.Where(d => CanAttackTarget(attacker, d)).ToList() : defenders;
                    result = Executor.OnSelectAttackTarget(attacker, targets);
                    if (result != null)
                        return result;
                }
            }

            } // end of if (attackers.Count > 0)

            if (battle.CanMainPhaseTwo)
                return ToMainPhase2();
            if (battle.CanEndPhase)
                return ToEndPhase();

            Logger.DebugWriteLine("No monster to attack, but can't leave battle phase.", true);
            BattlePhaseAction fallbackAction = Attack(battle.AttackableCards[0], (defenders.Count == 0) ? null : defenders[0]);
            _pendingAttacker = null; // don't fall into the preselected attack target logic which can cancel the attack and cause an infinite loop
            _pendingAttackTarget = null;
            return fallbackAction;
        }

        /// <summary>
        /// Called when the AI has to select one or more cards.
        /// </summary>
        /// <param name="cards">List of available cards.</param>
        /// <param name="min">Minimal quantity.</param>
        /// <param name="max">Maximal quantity.</param>
        /// <param name="hint">The hint message of the select.</param>
        /// <param name="cancelable">True if you can return an empty list.</param>
        /// <returns>A new list containing the selected cards.</returns>
        public IList<ClientCard> OnSelectCard(IList<ClientCard> cards, int min, int max, int hint, bool cancelable)
        {
            IList<ClientCard> result;

            // Check for the pendulum summon selection first.
            if (hint == HintMsg.SpSummon && _selectingPendulumSummon)
            {
                result = Executor.OnSelectPendulumSummon(cards, min, max);
                result = ValidateCardSelection(result, cards, min, max, cancelable);
                if (result != null)
                    return result;
            }

            // Attack target selection uses GameMessage.SelectCard.
            // Some scripts also use this HintMsg so check _pendingAttacker.
            if (hint == HintMsg.AttackTarget && _pendingAttacker != null)
            {
                if (_pendingAttackTarget != null && cards.Contains(_pendingAttackTarget))
                {
                    var target = new List<ClientCard> { _pendingAttackTarget };
                    return target;
                }
                else
                {
                    // TODO: Avoid this by redefining the attack logic.
                    Logger.DebugWriteLine("The preselected attack target is not in the list of legal targets.", true);
                    if (cancelable)
                    {
                        _attackersWithInvalidPreselectedTarget.Add(_pendingAttacker);
                        _pendingAttacker = null;
                        _pendingAttackTarget = null;
                        return new List<ClientCard>();
                    }
                    // else: use default selection below, which will attack the monster we don't want.
                }
            }

            // Check for the executor.
            result = Executor.OnSelectCard(cards, min, max, hint, cancelable);
            result = ValidateCardSelection(result, cards, min, max, cancelable);
            if (result != null)
                return result;

            CardSelector selector = null;
            if (hint == HintMsg.FusionMaterial || hint == HintMsg.SynchroMaterial || hint == HintMsg.XyzMaterial || hint == HintMsg.LinkMaterial)
            {
                if (m_materialSelector != null)
                {
                    //Logger.DebugWriteLine("m_materialSelector");
                    selector = m_materialSelector;
                }
                else
                {
                    if (hint == HintMsg.FusionMaterial)
                        result = Executor.OnSelectFusionMaterial(cards, min, max);
                    if (hint == HintMsg.SynchroMaterial)
                        result = Executor.OnSelectSynchroMaterial(cards, new List<ClientCard>(), 0, min, max);
                    if (hint == HintMsg.XyzMaterial)
                        result = Executor.OnSelectXyzMaterial(cards, min, max);
                    if (hint == HintMsg.LinkMaterial)
                        result = Executor.OnSelectLinkMaterial(cards, min, max);

                    result = ValidateCardSelection(result, cards, min, max, cancelable);
                    if (result != null)
                        return result;

                    // Update the next selector.
                    selector = GetSelectedCards();
                }
            }
            else
            {
                if (m_materialSelector != null && hint == m_materialSelectorHint)
                {
                    //Logger.DebugWriteLine("m_materialSelector hint match");
                    selector = m_materialSelector;
                }
                else
                {
                    // Update the next selector.
                    selector = GetSelectedCards();
                }
            }

            // If we selected a card, use this card.
            if (selector != null)
                return selector.Select(cards, min, max);

            // Always select the first available cards and choose the minimum.
            IList<ClientCard> selected = new List<ClientCard>();
            if (cards.Count >= min)
            {
                for (int i = 0; i < min; ++i)
                    selected.Add(cards[i]);
            }

            if (hint == HintMsg.AttackTarget && cancelable)
                Logger.DebugWriteLine("Attack target selection not covered by _pendingAttacker.", true);

            return selected;
        }

        private IList<ClientCard> ValidateCardSelection(IList<ClientCard> selected, IList<ClientCard> cards, int min, int max, bool cancelable)
        {
            if (selected == null)
                return null;

            bool validCount = selected.Count >= min && selected.Count <= max;
            if (cancelable && selected.Count == 0)
                validCount = true;

            if (!validCount || selected.Distinct().Count() != selected.Count || selected.Any(card => card == null || !cards.Contains(card)))
            {
                Logger.WriteErrorLine("Invalid card selection returned by executor, using default selection.");
                return null;
            }

            return selected;
        }

        /// <summary>
        /// Called when the AI can chain (activate) a card.
        /// </summary>
        /// <param name="cards">List of activable cards.</param>
        /// <param name="descs">List of effect descriptions.</param>
        /// <param name="forced">You can't return -1 if this param is true.</param>
        /// <param name="timing">Current hint timing</param>
        /// <returns>Index of the activated card or -1.</returns>
        public int OnSelectChain(IList<ClientCard> cards, IList<int> descs, IList<bool> forces, int timing = -1)
        {
            Executor.OnSelectChain(cards);
            foreach (CardExecutor exec in Executor.Executors)
            {
                for (int i = 0; i < cards.Count; ++i)
                {
                    ClientCard card = cards[i];
                    if (ShouldExecute(exec, card, ExecutorType.Activate, descs[i], timing))
                    {
                        _dialogs.SendChaining(card.Name);
                        return i;
                    }
                }
            }
            for (int i = 0; i < forces.Count; ++i)
            {
                if (forces[i])
                {
                    // If the card is forced, we have to activate it.
                    _dialogs.SendChaining(cards[i].Name);
                    return i;
                }
            }
            // Don't do anything.
            return -1;
        }
        
        /// <summary>
        /// Called when the AI has to use one or more counters.
        /// </summary>
        /// <param name="type">Type of counter to use.</param>
        /// <param name="quantity">Quantity of counter to select.</param>
        /// <param name="cards">List of available cards.</param>
        /// <param name="counters">List of available counters.</param>
        /// <returns>List of used counters.</returns>
        public IList<int> OnSelectCounter(int type, int quantity, IList<ClientCard> cards, IList<int> counters)
        {
            // Always select the first available counters.
            int[] used = new int[counters.Count];
            int i = 0;
            while (quantity > 0)
            {
                if (counters[i] >= quantity)
                {
                    used[i] = quantity;
                    quantity = 0;
                }
                else
                {
                    used[i] = counters[i];
                    quantity -= counters[i];
                }
                i++;
            }
            return used;
        }

        /// <summary>
        /// Called when the AI has to sort cards.
        /// </summary>
        /// <param name="cards">Cards to sort.</param>
        /// <returns>List of sorted cards.</returns>
        public IList<ClientCard> OnCardSorting(IList<ClientCard> cards)
        {

            IList<ClientCard> result = Executor.OnCardSorting(cards);
            if (result != null)
                return result;
            result = new List<ClientCard>();
            // TODO: use selector
            result = cards.ToList();
            return result;
        }

        /// <summary>
        /// Called when the AI has to choose to activate or not an effect.
        /// </summary>
        /// <param name="card">Card to activate.</param>
        /// <returns>True for yes, false for no.</returns>
        public bool OnSelectEffectYn(ClientCard card, int desc)
        {
            foreach (CardExecutor exec in Executor.Executors)
            {
                if (ShouldExecute(exec, card, ExecutorType.Activate, desc))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Called when the AI has to do something during the main phase.
        /// </summary>
        /// <param name="main">A lot of informations about the available actions.</param>
        /// <returns>A new MainPhaseAction containing the action to do.</returns>
        public MainPhaseAction OnSelectIdleCmd(MainPhase main)
        {
            _selectingPendulumSummon = false;
            CheckSurrender();
            foreach (CardExecutor exec in Executor.Executors)
            {
            	if (exec.Type == ExecutorType.GoToEndPhase && main.CanEndPhase && exec.Func()) // check if should enter end phase directly
                {
                    _dialogs.SendEndTurn();
                    return new MainPhaseAction(MainPhaseAction.MainAction.ToEndPhase);
                }
                if (exec.Type==ExecutorType.GoToBattlePhase && main.CanBattlePhase && exec.Func()) // check if should enter battle phase directly
                {
                    return new MainPhaseAction(MainPhaseAction.MainAction.ToBattlePhase);
                }
                // NOTICE: GoToBattlePhase and GoToEndPhase has no "card" can be accessed to ShouldExecute(), so instead use exec.Func() to check ...
                // enter end phase and enter battle pahse is in higher priority. 

                for (int i = 0; i < main.ActivableCards.Count; ++i)
                {
                    ClientCard card = main.ActivableCards[i];
                    if (ShouldExecute(exec, card, ExecutorType.Activate, main.ActivableDescs[i]))
                    {
                        _dialogs.SendActivate(card.Name);
                        return new MainPhaseAction(MainPhaseAction.MainAction.Activate, card.ActionActivateIndex[main.ActivableDescs[i]]);
                    }
                }
                foreach (ClientCard card in main.MonsterSetableCards)
                {
                    if (ShouldExecute(exec, card, ExecutorType.MonsterSet))
                    {
                        _dialogs.SendSetMonster();
                        return new MainPhaseAction(MainPhaseAction.MainAction.SetMonster, card.ActionIndex);
                    }
                }
                foreach (ClientCard card in main.ReposableCards)
                {
                    if (ShouldExecute(exec, card, ExecutorType.Repos))
                        return new MainPhaseAction(MainPhaseAction.MainAction.Repos, card.ActionIndex);
                }
                foreach (ClientCard card in main.SpecialSummonableCards)
                {
                    if (ShouldExecute(exec, card, ExecutorType.SpSummon))
                    {
                        ClientCard leftScale = Executor.Util.GetPZone(0, 0);
                        ClientCard rightScale = Executor.Util.GetPZone(0, 1);
                        _selectingPendulumSummon = card.HasType(CardType.Pendulum)
                            && (card == leftScale || card == rightScale);
                        if (!_selectingPendulumSummon)
                            SayChosenSummon(card);
                        return new MainPhaseAction(MainPhaseAction.MainAction.SpSummon, card.ActionIndex);
                    }
                }
                foreach (ClientCard card in main.SummonableCards)
                {
                    if (ShouldExecute(exec, card, ExecutorType.Summon))
                    {
                        SayChosenSummon(card);
                        return new MainPhaseAction(MainPhaseAction.MainAction.Summon, card.ActionIndex);
                    }
                    if (ShouldExecute(exec, card, ExecutorType.SummonOrSet))
                    {
                        if (main.MonsterSetableCards.Contains(card) && Executor.OnSelectMonsterSummonOrSet(card))
                        {
                            _dialogs.SendSetMonster();
                            return new MainPhaseAction(MainPhaseAction.MainAction.SetMonster, card.ActionIndex);
                        }
                        SayChosenSummon(card);
                        return new MainPhaseAction(MainPhaseAction.MainAction.Summon, card.ActionIndex);
                    }
                }
                foreach (ClientCard card in main.SpellSetableCards)
                {
                    if (ShouldExecute(exec, card, ExecutorType.SpellSet))
                        return new MainPhaseAction(MainPhaseAction.MainAction.SetSpell, card.ActionIndex);
                }
            }

            if (main.CanBattlePhase && (Duel.Fields[0].HasAttackingMonster() || !main.CanEndPhase))
                return new MainPhaseAction(MainPhaseAction.MainAction.ToBattlePhase);

            _dialogs.SendEndTurn();
            return new MainPhaseAction(MainPhaseAction.MainAction.ToEndPhase); 
        }

        /// <summary>
        /// Called when the AI has to select an option.
        /// </summary>
        /// <param name="options">List of available options.</param>
        /// <returns>Index of the selected option.</returns>
        public int OnSelectOption(IList<int> options)
        {
            int selectorSelected = m_option;
            m_option = -1;

            int result = Executor.OnSelectOption(options);
            if (result >= 0 && result < options.Count)
                return result;

            if (selectorSelected >= 0 && selectorSelected < options.Count)
                return selectorSelected;

            return 0; // Always select the first option.
        }

        public uint OnSelectPlace(int cardId, int count, uint available)
        {
            if (count > 1)
            {
                m_place = 0;
                return OnSelectDisfield(cardId, count, available);
            }

            int player;
            CardLocation location;
            int filter;
            if ((available & 0x7fu) != 0)
            {
                player = 0;
                location = CardLocation.MonsterZone;
                filter = (int)(available & (uint)Zones.MonsterZones);
            }
            else if ((available & 0x1f00u) != 0)
            {
                player = 0;
                location = CardLocation.SpellZone;
                filter = (int)((available >> 8) & (uint)Zones.SpellZones);
            }
            else if ((available & 0x2000u) != 0)
            {
                player = 0;
                location = CardLocation.FieldZone;
                filter = Zones.FieldZone;
            }
            else if ((available & 0xc000u) != 0)
            {
                player = 0;
                location = CardLocation.PendulumZone;
                filter = (int)((available >> 14) & (uint)Zones.PendulumZones);
            }
            else if ((available & 0x7f0000u) != 0)
            {
                player = 1;
                location = CardLocation.MonsterZone;
                filter = (int)((available >> 16) & (uint)Zones.MonsterZones);
            }
            else if ((available & 0x1f000000u) != 0)
            {
                player = 1;
                location = CardLocation.SpellZone;
                filter = (int)((available >> 24) & (uint)Zones.SpellZones);
            }
            else if ((available & 0x20000000u) != 0)
            {
                player = 1;
                location = CardLocation.FieldZone;
                filter = Zones.FieldZone;
            }
            else
            {
                player = 1;
                location = CardLocation.PendulumZone;
                filter = (int)((available >> 30) & (uint)Zones.PendulumZones);
            }

            int selector_selected = m_place;
            m_place = 0;

            int executor_selected = Executor.OnSelectPlace(cardId, player, location, filter);

            if ((executor_selected & filter) > 0)
                filter &= executor_selected;
            else if ((selector_selected & filter) > 0)
                filter &= selector_selected;
            else if (SpeedSquare && player == 0 && location == CardLocation.MonsterZone)
                filter = SpeedSquareZone(cardId, filter);

            // TODO: Some helpers for prefering linked zones or non-linked zones

            int sequence = 0;
            if (location != CardLocation.PendulumZone && location != CardLocation.FieldZone)
            {
                if ((filter & Zones.z2) != 0) sequence = 2;
                else if ((filter & Zones.z1) != 0) sequence = 1;
                else if ((filter & Zones.z3) != 0) sequence = 3;
                else if ((filter & Zones.z0) != 0) sequence = 0;
                else if ((filter & Zones.z4) != 0) sequence = 4;
                else if ((filter & Zones.z6) != 0) sequence = 6;
                else if ((filter & Zones.z5) != 0) sequence = 5;
            }
            else
            {
                location = CardLocation.SpellZone;
                if ((filter & Zones.FieldZone) != 0) sequence = 5;
                if ((filter & Zones.z0) != 0) sequence = 6;
                if ((filter & Zones.z1) != 0) sequence = 7;
            }
            return 1u << (player * 16 + (location == CardLocation.MonsterZone ? 0 : 8) + sequence);
        }

        /// <summary>
        /// Speed Square: the Monster Zone (one bit of filter) for a monster of ours, by what it
        /// could attack from there: an Extra Monster Zone (anyone) first; then the Main Monster
        /// Zone facing a player with no monsters, then one facing a monster its ATK beats, the
        /// player with fewer LP first; never one facing a player who is out, if there's another.
        /// Between equals, a corner (shared with one neighbour) before the centre (shared with
        /// both, as their Extra Monster Zone).
        /// </summary>
        private int SpeedSquareZone(int cardId, int filter)
        {
            NamedCard data = NamedCard.Get(cardId);
            int atk = data != null ? System.Math.Max(0, data.Attack) : 0;
            int best = -1;
            double bestScore = double.MinValue;
            for (int seq = 0; seq < 7; ++seq)
            {
                if ((filter & (1 << seq)) == 0)
                    continue;
                double score;
                if (seq >= 5)
                    score = 4;
                else if (seq < 1 || seq > 3)
                    score = -1;
                else
                {
                    int side = seq;
                    if (Duel.SideOut[side] || !Duel.IsOpponent(side))
                        score = -10;
                    else
                    {
                        List<ClientCard> theirs = Duel.Sides[side].GetMonsters();
                        if (theirs.Count == 0)
                            score = 3;
                        else if (atk > 0 && theirs.Any(m => m.IsFaceup() && m.GetDefensePower() < atk))
                            score = 2;
                        else
                            score = 0;
                        score -= Duel.Sides[side].LifePoints / 1000000.0;
                        score -= (seq == 2) ? 0.5 : 0.25;
                    }
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    best = seq;
                }
            }
            return best >= 0 ? (1 << best) : filter;
        }

        public uint OnSelectDisfield(int hint, int count, uint available)
        {
            int required = System.Math.Max(1, count);
            uint executorSelected = Executor.OnSelectDisfield(hint, count, available) & available;
            int executorSelectedCount = 0;
            for (uint pending = executorSelected; pending != 0; pending &= pending - 1u)
                ++executorSelectedCount;
            bool selectsMirroredExtraMonsterZones =
                (executorSelected & ((1u << 5) | (1u << 22))) == ((1u << 5) | (1u << 22))
                || (executorSelected & ((1u << 6) | (1u << 21))) == ((1u << 6) | (1u << 21));
            if (executorSelectedCount == required && !selectsMirroredExtraMonsterZones)
                return executorSelected;

            // Select zones in central order, opponent's zones first.
            IList<uint> zones = new List<uint>();
            int[] monsterZoneOrder = { 2, 1, 3, 0, 4, 6, 5 };
            int[] spellZoneOrder = { 2, 1, 3, 0, 4 };
            foreach (int player in new[] { 1, 0 })
            {
                int offset = player * 16;
                foreach (int sequence in monsterZoneOrder)
                {
                    uint zone = 1u << (offset + sequence);
                    if ((available & zone) != 0)
                        zones.Add(zone);
                }
                foreach (int sequence in spellZoneOrder)
                {
                    uint zone = 1u << (offset + 8 + sequence);
                    if ((available & zone) != 0)
                        zones.Add(zone);
                }
            }
            foreach (int player in new[] { 0, 1 })
            {
                int offset = player * 16 + 8;
                foreach (int sequence in new[] { 5, 7, 6 })
                {
                    uint zone = 1u << (offset + sequence);
                    if ((available & zone) != 0)
                        zones.Add(zone);
                }
            }

            uint selected = 0;
            int remaining = required;
            foreach (uint zone in zones)
            {
                if (remaining == 0)
                    break;

                // Each extra monster zone has two protocol coordinates, but selecting both is invalid.
                if ((zone == (1u << 5) && (selected & (1u << 22)) != 0)
                    || (zone == (1u << 22) && (selected & (1u << 5)) != 0)
                    || (zone == (1u << 6) && (selected & (1u << 21)) != 0)
                    || (zone == (1u << 21) && (selected & (1u << 6)) != 0))
                    continue;

                selected |= zone;
                --remaining;
            }
            return selected;
        }

        /// <summary>
        /// Called when the AI has to select a card position.
        /// </summary>
        /// <param name="cardId">Id of the card to position on the field.</param>
        /// <param name="positions">List of available positions.</param>
        /// <returns>Selected position.</returns>
        public CardPosition OnSelectPosition(int cardId, IList<CardPosition> positions)
        {
            CardPosition executor_selected = Executor.OnSelectPosition(cardId, positions);

            CardPosition selector_selected = GetSelectedPosition();

            // Selects the selected position if available, the first available otherwise.
            if (positions.Contains(executor_selected))
                return executor_selected;
            if (positions.Contains(selector_selected))
                return selector_selected;

            return positions[0];
        }

        /// <summary>
        /// Called when the AI has to tribute for a synchro monster or ritual monster.
        /// </summary>
        /// <param name="cards">Available optional cards.</param>
        /// <param name="mandatoryCards">Cards that must be included.</param>
        /// <param name="sum">Result of the operation.</param>
        /// <param name="min">Minimum cards.</param>
        /// <param name="max">Maximum cards.</param>
        /// <param name="exactEqual">True for exact equality; false for the greater-than mode.</param>
        /// <returns></returns>
        public IList<ClientCard> OnSelectSum(IList<ClientCard> cards, IList<ClientCard> mandatoryCards,
            int sum, int min, int max, int hint, bool exactEqual)
        {
            IList<ClientCard> selected = Executor.OnSelectSum(cards, mandatoryCards, sum, min, max,
                hint, exactEqual);
            if (IsValidSumSelection(selected, cards, mandatoryCards, sum, min, max, exactEqual))
                return selected;

            if (hint == HintMsg.Release || hint == HintMsg.SynchroMaterial)
            {
                if (m_materialSelector != null)
                {
                    CardSelector selector = m_materialSelector;
                    selected = selector.Select(cards, min, max);
                }
                else
                {
                    switch (hint)
                    {
                        case HintMsg.SynchroMaterial:
                            selected = Executor.OnSelectSynchroMaterial(cards, mandatoryCards,
                                sum, min, max);
                            break;
                        case HintMsg.Release:
                            selected = Executor.OnSelectRitualTribute(cards, mandatoryCards,
                                sum, min, max, exactEqual);
                            break;
                    }
                }
                if (IsValidSumSelection(selected, cards, mandatoryCards, sum, min, max, exactEqual))
                    return selected;
            }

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

            selected = FindSumSelection(orderedCards, mandatoryCards, sum, min, max, exactEqual);
            if (selected != null)
                return selected;

            Logger.WriteErrorLine("Fail to select sum.");
            return new List<ClientCard>();
        }

        private bool CanReachSum(IList<ClientCard> cards, int index, long currentSum, int min, int max)
        {
            if (currentSum > max)
                return false;
            if (index == cards.Count)
                return currentSum >= min && currentSum <= max;

            ClientCard card = cards[index];
            if (CanReachSum(cards, index + 1, currentSum + card.OpParam1, min, max))
                return true;
            return card.OpParam2 > 0 && card.OpParam2 != card.OpParam1
                && CanReachSum(cards, index + 1, currentSum + card.OpParam2, min, max);
        }

        private bool IsValidSumSelection(IList<ClientCard> selected, IList<ClientCard> cards,
            IList<ClientCard> mandatoryCards, int sum, int min, int max, bool exactEqual)
        {
            if (selected == null || selected.Distinct().Count() != selected.Count
                || selected.Any(card => card == null || !cards.Contains(card)))
                return false;

            if (exactEqual && (selected.Count < min || selected.Count > max))
                return false;

            IList<ClientCard> allSelected = mandatoryCards.Concat(selected).ToList();
            if (exactEqual)
                return CanReachSum(allSelected, 0, 0, sum, sum);

            // OCGCore's greater-than mode accepts only a minimal set: its maximum
            // possible sum reaches the target, but removing the smallest minimum
            // contribution would no longer reach it.
            if (allSelected.Count == 0)
                return sum <= 0;

            long minimumSum = 0;
            long maximumSum = 0;
            int smallestMinimum = int.MaxValue;
            foreach (ClientCard card in allSelected)
            {
                int minimum = card.OpParam2 > 0 ? System.Math.Min(card.OpParam1, card.OpParam2) : card.OpParam1;
                int maximum = System.Math.Max(card.OpParam1, card.OpParam2);
                minimumSum += minimum;
                maximumSum += maximum;
                smallestMinimum = System.Math.Min(smallestMinimum, minimum);
            }
            return IsValidGreaterSum(minimumSum, maximumSum, smallestMinimum, sum);
        }

        public IList<ClientCard> FindSumSelection(IList<ClientCard> cards, IList<ClientCard> mandatoryCards,
            int sum, int min, int max, bool exactEqual)
        {
            if (!exactEqual)
            {
                long minimumSum = 0;
                long maximumSum = 0;
                int smallestMinimum = int.MaxValue;
                foreach (ClientCard card in mandatoryCards)
                {
                    int minimum = card.OpParam2 > 0 ? System.Math.Min(card.OpParam1, card.OpParam2) : card.OpParam1;
                    minimumSum += minimum;
                    maximumSum += System.Math.Max(card.OpParam1, card.OpParam2);
                    smallestMinimum = System.Math.Min(smallestMinimum, minimum);
                }

                IList<ClientCard> result = new List<ClientCard>();
                long[] remainingMaximums = new long[cards.Count + 1];
                for (int i = cards.Count - 1; i >= 0; --i)
                {
                    remainingMaximums[i] = remainingMaximums[i + 1]
                        + System.Math.Max(cards[i].OpParam1, cards[i].OpParam2);
                }
                return TrySelectGreaterSum(cards, remainingMaximums, sum, 0, minimumSum, maximumSum,
                    smallestMinimum, mandatoryCards.Count, result) ? result : null;
            }

            HashSet<long> mandatorySums = new HashSet<long> { 0 };
            foreach (ClientCard card in mandatoryCards)
            {
                HashSet<long> nextSums = new HashSet<long>();
                foreach (long current in mandatorySums)
                {
                    if (current + card.OpParam1 <= sum)
                        nextSums.Add(current + card.OpParam1);
                    if (card.OpParam2 > 0 && card.OpParam2 != card.OpParam1 && current + card.OpParam2 <= sum)
                        nextSums.Add(current + card.OpParam2);
                }
                mandatorySums = nextSums;
            }

            HashSet<long> optionalSums = new HashSet<long>(mandatorySums.Select(value => (long)sum - value));
            long maximumOptionalSum = optionalSums.Count > 0 ? optionalSums.Max() : -1;
            int maximumCount = System.Math.Min(max, cards.Count);
            for (int count = min; count <= maximumCount; ++count)
            {
                IList<ClientCard> result = new List<ClientCard>();
                var failed = new HashSet<System.Tuple<int, int, long>>();
                if (TrySelectCardsBySum(cards, optionalSums, maximumOptionalSum, 0, count, 0, result, failed))
                    return result;
            }
            return null;
        }

        private bool TrySelectCardsBySum(IList<ClientCard> cards, ISet<long> targetSums, long maximumTarget,
            int index, int remainingCount, long currentSum, IList<ClientCard> result,
            ISet<System.Tuple<int, int, long>> failed)
        {
            if (remainingCount == 0)
                return targetSums.Contains(currentSum);
            if (currentSum > maximumTarget || cards.Count - index < remainingCount)
                return false;

            var state = System.Tuple.Create(index, remainingCount, currentSum);
            if (failed.Contains(state))
                return false;

            ClientCard card = cards[index];
            result.Add(card);
            if (card.OpParam2 > 0 && card.OpParam2 != card.OpParam1
                && TrySelectCardsBySum(cards, targetSums, maximumTarget, index + 1, remainingCount - 1,
                    currentSum + card.OpParam2, result, failed))
                return true;
            if (TrySelectCardsBySum(cards, targetSums, maximumTarget, index + 1, remainingCount - 1,
                currentSum + card.OpParam1, result, failed))
                return true;
            result.RemoveAt(result.Count - 1);

            if (TrySelectCardsBySum(cards, targetSums, maximumTarget, index + 1, remainingCount, currentSum, result, failed))
                return true;

            failed.Add(state);
            return false;
        }

        private bool TrySelectGreaterSum(IList<ClientCard> cards, IList<long> remainingMaximums,
            int sum, int index, long minimumSum, long maximumSum, int smallestMinimum,
            int selectedCount, IList<ClientCard> result)
        {
            if (selectedCount > 0 && IsValidGreaterSum(minimumSum, maximumSum, smallestMinimum, sum))
                return true;
            if (selectedCount > 0 && minimumSum - smallestMinimum >= sum)
                return false;
            if (index >= cards.Count || maximumSum + remainingMaximums[index] < sum)
                return false;

            ClientCard card = cards[index];
            int minimum = card.OpParam2 > 0 ? System.Math.Min(card.OpParam1, card.OpParam2) : card.OpParam1;
            result.Add(card);
            if (TrySelectGreaterSum(cards, remainingMaximums, sum, index + 1, minimumSum + minimum,
                maximumSum + System.Math.Max(card.OpParam1, card.OpParam2),
                System.Math.Min(smallestMinimum, minimum), selectedCount + 1, result))
                return true;
            result.RemoveAt(result.Count - 1);

            return TrySelectGreaterSum(cards, remainingMaximums, sum, index + 1, minimumSum, maximumSum,
                smallestMinimum, selectedCount, result);
        }

        private bool IsValidGreaterSum(long minimumSum, long maximumSum, int smallestMinimum, int sum)
        {
            return maximumSum >= sum && minimumSum - smallestMinimum < sum;
        }

        /// <summary>
        /// Called when the AI has to tribute one or more cards.
        /// </summary>
        /// <param name="cards">List of available cards.</param>
        /// <param name="min">Minimum tribute value.</param>
        /// <param name="max">Maximum tribute value.</param>
        /// <param name="hint">The hint message of the select.</param>
        /// <param name="cancelable">True if you can return an empty list.</param>
        /// <returns>A new list containing the tributed cards.</returns>
        public IList<ClientCard> OnSelectTribute(IList<ClientCard> cards, int min, int max, int hint, bool cancelable)
        {
            IList<ClientCard> selected = Executor.OnSelectTribute(cards, min, max, hint, cancelable);
            bool validCancellation = selected != null && cancelable && selected.Count == 0;
            bool validSelection = selected != null
                && selected.Distinct().Count() == selected.Count
                && selected.All(card => cards.Contains(card))
                && IsValidTributeSelection(selected, min, max);
            if (validCancellation || validSelection)
                return selected;

            List<ClientCard> sorted = new List<ClientCard>();
            sorted.AddRange(cards);
            sorted.Sort(CardContainer.CompareCardAttack);

            IList<ClientCard> result = FindTributeSelection(sorted, min, max);
            if (result != null)
                return result;

            Logger.WriteErrorLine("Fail to select tribute.");
            return new List<ClientCard>();
        }

        public bool IsValidTributeSelection(IList<ClientCard> selected, int min, int max)
        {
            return selected != null && selected.All(card => card != null)
                && CanReachSum(selected, 0, 0, min, max);
        }

        public IList<ClientCard> FindTributeSelection(IList<ClientCard> cards, int min, int max, bool preferMaximumCount = false)
        {
            ISet<long> targetSums = new HashSet<long>();
            for (int value = min; value <= max; ++value)
                targetSums.Add(value);

            int maximumCount = System.Math.Min(max, cards.Count);
            for (int offset = 0; offset <= maximumCount; ++offset)
            {
                int count = preferMaximumCount ? maximumCount - offset : offset;
                IList<ClientCard> selected = new List<ClientCard>();
                ISet<System.Tuple<int, int, long>> failed = new HashSet<System.Tuple<int, int, long>>();
                if (TrySelectCardsBySum(cards, targetSums, max, 0, count, 0, selected, failed))
                    return selected;
            }
            return null;
        }

        /// <summary>
        /// Called when the AI has to select yes or no.
        /// </summary>
        /// <param name="desc">Id of the question.</param>
        /// <returns>True for yes, false for no.</returns>
        public bool OnSelectYesNo(int desc)
        {
            int selected = m_yesno;
            m_yesno = -1;
            if (selected != -1)
                return selected > 0;
            return Executor.OnSelectYesNo(desc);
        }

        /// <summary>
        /// Called when the AI has to select if to continue attacking when replay.
        /// </summary>
        /// <returns>True for yes, false for no.</returns>
        public bool OnSelectBattleReplay()
        {
            return Executor.OnSelectBattleReplay();
        }

        /// <summary>
        /// Called when the AI has to decide whether the pending attack should be a direct attack.
        /// </summary>
        public bool OnSelectBattleDirectAttack()
        {
            bool preselectedAnswer = _pendingAttackTarget == null;
            return Executor.OnSelectBattleDirectAttack(_pendingAttacker, preselectedAnswer);
        }

        /// <summary>
        /// Called when the AI has to declare a card.
        /// </summary>
        /// <param name="avail">Available card's ids.</param>
        /// <returns>Id of the selected card.</returns>
        public int OnAnnounceCard(IList<int> avail)
        {
            int announced = m_announce;
            m_announce = 0;

            int selected = Executor.OnAnnounceCard(avail);
            if (avail.Contains(selected))
                return selected;
            if (avail.Contains(announced))
                return announced;
            else if (announced > 0)
                Logger.WriteErrorLine("Pre-announced card cant be used: " + announced);
            // Bot Theater: with nothing chosen, declare any card that fits, at random (the
            // first in the list was always the lowest card number: "Parallel Teleport").
            return avail[Program.Rand.Next(avail.Count)];
        }

        // _ Others functions _
        // Those functions are used by the AI behavior.

        
        private CardSelector m_materialSelector;
        private int m_materialSelectorHint;
        private int m_place;
        private int m_option;
        private int m_number;
        private int m_announce;
        private int m_yesno;
        private IList<CardAttribute> m_attributes = new List<CardAttribute>();
        private IList<CardSelector> m_selector = new List<CardSelector>();
        private IList<CardPosition> m_position = new List<CardPosition>();
        private int m_selector_pointer = -1;
        private IList<CardRace> m_races = new List<CardRace>();

        public void SelectCard(ClientCard card)
        {
            m_selector_pointer = m_selector.Count();
            m_selector.Add(new CardSelector(card));
        }

        public void SelectCard(IList<ClientCard> cards)
        {
            m_selector_pointer = m_selector.Count();
            m_selector.Add(new CardSelector(cards));
        }

        public void SelectCard(int cardId)
        {
            m_selector_pointer = m_selector.Count();
            m_selector.Add(new CardSelector(cardId));
        }

        public void SelectCard(IList<int> ids)
        {
            m_selector_pointer = m_selector.Count();
            m_selector.Add(new CardSelector(ids));
        }

        public void SelectCard(params int[] ids)
        {
            m_selector_pointer = m_selector.Count();
            m_selector.Add(new CardSelector(ids));
        }

        public void SelectCard(CardLocation loc)
        {
            m_selector_pointer = m_selector.Count();
            m_selector.Add(new CardSelector(loc));
        }

        public void SelectNextCard(ClientCard card)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectNextCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(card));
        }

        public void SelectNextCard(IList<ClientCard> cards)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectNextCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(cards));
        }

        public void SelectNextCard(int cardId)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectNextCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(cardId));
        }

        public void SelectNextCard(IList<int> ids)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectNextCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(ids));
        }

        public void SelectNextCard(params int[] ids)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectNextCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(ids));
        }

        public void SelectNextCard(CardLocation loc)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectNextCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(loc));
        }

        public void SelectThirdCard(ClientCard card)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectThirdCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(card));
        }

        public void SelectThirdCard(IList<ClientCard> cards)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectThirdCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(cards));
        }

        public void SelectThirdCard(int cardId)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectThirdCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(cardId));
        }

        public void SelectThirdCard(IList<int> ids)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectThirdCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(ids));
        }

        public void SelectThirdCard(params int[] ids)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectThirdCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(ids));
        }

        public void SelectThirdCard(CardLocation loc)
        {
            if (m_selector_pointer == -1)
            {
                //Logger.WriteErrorLine("Called SelectThirdCard() before SelectCard()");
                m_selector_pointer = 0;
            }
            m_selector.Insert(m_selector_pointer, new CardSelector(loc));
        }

        public void SelectMaterials(ClientCard card, int hint = 0)
        {
            m_materialSelector = new CardSelector(card);
            m_materialSelectorHint = hint;
        }

        public void SelectMaterials(IList<ClientCard> cards, int hint = 0)
        {
            m_materialSelector = new CardSelector(cards);
            m_materialSelectorHint = hint;
        }

        public void SelectMaterials(int cardId, int hint = 0)
        {
            m_materialSelector = new CardSelector(cardId);
            m_materialSelectorHint = hint;
        }

        public void SelectMaterials(IList<int> ids, int hint = 0)
        {
            m_materialSelector = new CardSelector(ids);
            m_materialSelectorHint = hint;
        }

        public void SelectMaterials(CardLocation loc, int hint = 0)
        {
            m_materialSelector = new CardSelector(loc);
            m_materialSelectorHint = hint;
        }

        public void CleanSelectMaterials()
        {
            m_materialSelector = null;
            m_materialSelectorHint = 0;
        }

        public bool HaveSelectedCards()
        {
            return m_selector.Count > 0 || m_materialSelector != null;
        }

        public bool HaveSelectedPosition()
        {
            return m_position.Count > 0;
        }

        public CardSelector GetSelectedCards()
        {
            CardSelector selected = null;
            if (m_selector.Count > 0)
            {
                selected = m_selector[m_selector.Count - 1];
                m_selector.RemoveAt(m_selector.Count - 1);
            }
            return selected;
        }

        public CardPosition GetSelectedPosition()
        {
            CardPosition selected = CardPosition.FaceUpAttack;
            if (m_position.Count > 0)
            {
                selected = m_position[0];
                m_position.RemoveAt(0);
            }
            return selected;
        }

        public void SelectPosition(CardPosition pos)
        {
            m_position.Add(pos);
        }

        public void SelectPlace(int zones)
        {
            m_place = zones;
        }

        public void SelectOption(int opt)
        {
            m_option = opt;
        }

        public void SelectNumber(int number)
        {
            m_number = number;
        }

        public void SelectAttribute(CardAttribute attribute)
        {
            m_attributes.Clear();
            m_attributes.Add(attribute);
        }

        public void SelectAttributes(CardAttribute[] attributes)
        {
            m_attributes.Clear();
            foreach (CardAttribute attribute in attributes)
                m_attributes.Add(attribute);
        }

        public void SelectRace(CardRace race)
        {
            m_races.Clear();
            m_races.Add(race);
        }

        public void SelectRaces(CardRace[] races)
        {
            m_races.Clear();
            foreach (CardRace race in races)
                m_races.Add(race);
        }

        public void SelectAnnounceID(int id)
        {
            m_announce = id;
        }

        public void SelectYesNo(bool opt)
        {
            m_yesno = opt ? 1 : 0;
        }

        /// <summary>
        /// Called when the AI has to declare a number.
        /// </summary>
        /// <param name="numbers">List of available numbers.</param>
        /// <returns>Index of the selected number.</returns>
        public int OnAnnounceNumber(IList<int> numbers)
        {
            int selected = m_number;
            m_number = -1;
            if (numbers.Contains(selected))
                return numbers.IndexOf(selected);

            return Program.Rand.Next(0, numbers.Count); // Returns a random number.
        }

        /// <summary>
        /// Called when the AI has to declare one or more attributes.
        /// </summary>
        /// <param name="count">Quantity of attributes to declare.</param>
        /// <param name="attributes">List of available attributes.</param>
        /// <returns>A list of the selected attributes.</returns>
        public virtual IList<CardAttribute> OnAnnounceAttrib(int count, IList<CardAttribute> attributes)
        {
            IList<CardAttribute> foundAttributes = m_attributes.Where(attributes.Contains).Distinct().Take(count).ToList();
            m_attributes.Clear();
            foreach (CardAttribute attribute in attributes)
            {
                if (foundAttributes.Count >= count)
                    break;
                if (!foundAttributes.Contains(attribute))
                    foundAttributes.Add(attribute);
            }

            return foundAttributes;
        }

        /// <summary>
        /// Called when the AI has to declare one or more races.
        /// </summary>
        /// <param name="count">Quantity of races to declare.</param>
        /// <param name="races">List of available races.</param>
        /// <returns>A list of the selected races.</returns>
        public virtual IList<CardRace> OnAnnounceRace(int count, IList<CardRace> races)
        {
            IList<CardRace> foundRaces = m_races.Where(races.Contains).Distinct().Take(count).ToList();
            m_races.Clear();
            foreach (CardRace race in races)
            {
                if (foundRaces.Count >= count)
                    break;
                if (!foundRaces.Contains(race))
                    foundRaces.Add(race);
            }

            return foundRaces;
        }

        public BattlePhaseAction Attack(ClientCard attacker, ClientCard defender)
        {
            if (defender == null)
                attacker = WeakestFinisher(attacker);
            if (defender != null)
            {
                string cardName = defender.Name ?? "monster";
                _dialogs.SendAttack(attacker.Name, cardName);
            }
            else
            {
                _dialogs.SendDirectAttack(attacker.Name);
            }
            _pendingAttacker = attacker;
            _pendingAttackTarget = defender;
            if (FourPlayerAttackDecided != null)
                FourPlayerAttackDecided(attacker, defender);
            return new BattlePhaseAction(BattlePhaseAction.BattleAction.Attack, attacker.ActionIndex);
        }

        /// <summary>
        /// Bot Theater, four players and three-a-side: a direct attack that would knock its target
        /// out (ATK at least their LP) is made by our weakest monster that still would and may
        /// attack directly now, keeping the stronger ones for other attacks. Speed Square instead:
        /// an Extra Monster Zone monster's direct attack (it may attack anyone) is made by a Main
        /// Monster Zone monster facing the same player if that one can knock them out, keeping
        /// the Extra Monster Zone monster for the others.
        /// </summary>
        private ClientCard WeakestFinisher(ClientCard attacker)
        {
            if (attacker == null || !Duel.IsFourPlayer || Duel.BattlePhase == null)
                return attacker;
            if (SpeedSquare)
                return MainZoneFinisher(attacker);
            int side = Duel.DirectAttackTarget();
            if (side <= 0)
                return attacker;
            int lp = Duel.Sides[side].LifePoints;
            if (lp <= 0 || attacker.Attack < lp)
                return attacker;
            ClientCard weakest = attacker;
            foreach (ClientCard card in Duel.BattlePhase.AttackableCards)
            {
                if (card != null && card.CanDirectAttack && card.Attack >= lp && card.Attack < weakest.Attack
                        && !_attackersWithInvalidPreselectedTarget.Contains(card))
                    weakest = card;
            }
            if (weakest != attacker)
                Logger.DebugWriteLine("Direct attack: " + weakest.Name + " (" + weakest.Attack + ") instead of " + attacker.Name
                    + " (" + attacker.Attack + ") is enough for " + lp + " LP.");
            return weakest;
        }

        // Speed Square: see WeakestFinisher.
        private ClientCard MainZoneFinisher(ClientCard attacker)
        {
            if (attacker.Location != CardLocation.MonsterZone || FacedSide(attacker) >= 0)
                return attacker;    // (not an Extra Monster Zone monster)
            int side = Duel.DirectAttackTarget();
            if (side <= 0)
                return attacker;
            int lp = Duel.Sides[side].LifePoints;
            if (lp <= 0)
                return attacker;
            ClientCard finisher = null;
            foreach (ClientCard card in Duel.BattlePhase.AttackableCards)
            {
                if (card != null && card != attacker && card.CanDirectAttack && FacedSide(card) == side && card.Attack >= lp
                        && !_attackersWithInvalidPreselectedTarget.Contains(card)
                        && (finisher == null || card.Attack < finisher.Attack))
                    finisher = card;
            }
            if (finisher == null)
                return attacker;
            Logger.DebugWriteLine("Speed Square direct attack: " + finisher.Name + " (Main Monster Zone, " + finisher.Attack
                + ") instead of " + attacker.Name + " (Extra Monster Zone) is enough for " + lp + " LP.");
            return finisher;
        }

        public BattlePhaseAction ToEndPhase()
        {
            _dialogs.SendEndTurn();
            return new BattlePhaseAction(BattlePhaseAction.BattleAction.ToEndPhase);
        }
        public BattlePhaseAction ToMainPhase2()
        {
            return new BattlePhaseAction(BattlePhaseAction.BattleAction.ToMainPhaseTwo);
        }

        private bool ShouldExecute(CardExecutor exec, ClientCard card, ExecutorType type, int desc = -1, int timing = -1)
        {
            Executor.SetCard(type, card, desc, timing);
            if (card.Id != 0 && type == ExecutorType.Activate)
            {
                if (_activatedCards.ContainsKey(card.Id) && _activatedCards[card.Id] >= 9)
                    return false;
                if (!Executor.OnPreActivate(card))
                    return false;
            }
            bool result = card != null && exec.Type == type &&
                (exec.CardId == -1 || card.IsOriginalCode(exec.CardId)) &&
                (exec.Func == null || exec.Func());
            if (card.Id != 0 && type == ExecutorType.Activate && result)
            {
                int count = card.IsDisabled() ? 3 : 1;
                if (!_activatedCards.ContainsKey(card.Id))
                {
                    _activatedCards.Add(card.Id, count);
                }
                else
                {
                    _activatedCards[card.Id] += count;
                }
            }
            return result;
        }
    }
}
