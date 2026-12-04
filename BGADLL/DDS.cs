using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using static BGADLL.Macros;

namespace BGADLL
{
    public class DDS
    {
        // ===== Backend detection =====
        private static readonly bool _useHaglund;
        public static bool UseHaglund => _useHaglund;

        static DDS()
        {
            // Optional override for testing/diagnostics: force a specific DDS
            // backend regardless of which native libraries are present. Accepts
            // "haglund" or "bcalcdds" (case-insensitive) via the BGA_DDS_BACKEND
            // environment variable. Lets a Windows x64 build run the Haglund path
            // (the one used on macOS) for implementation-vs-platform A/B testing.
            string forced = Environment.GetEnvironmentVariable("BGA_DDS_BACKEND");
            if (!string.IsNullOrWhiteSpace(forced))
            {
                _useHaglund = forced.Trim().Equals("haglund", StringComparison.OrdinalIgnoreCase);
                return;
            }

            // Default: try bcalcdds first (existing behavior), fall back to Haglund's dds.dll
            try
            {
                bcalcDDS_delete(IntPtr.Zero); // harmless call to probe the library
                _useHaglund = false;
            }
            catch (DllNotFoundException)
            {
                _useHaglund = true;
            }
        }

        // ===== bcalcdds native imports =====
        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr bcalcDDS_new(IntPtr format, IntPtr hands, Int32 strain, Int32 leader);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr bcalcDDS_clone(IntPtr solver);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void bcalcDDS_delete(IntPtr solver);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int bcalcDDS_getTricksToTake(IntPtr solver);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int bcalcDDS_getTricksToTakeEx(IntPtr solver, Int32 tricks_target, IntPtr card);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void bcalcDDS_exec(IntPtr solver, IntPtr cmds);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr bcalcDDS_getCards(IntPtr solver, IntPtr result, Int32 player, Int32 suit);

        [DllImport("libbcalcdds.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr bcalcDDS_getLastError(IntPtr solver);

        // ===== Haglund DDS via the shared Dds binding (see DdsInterop.cs) =====
        // The hand-rolled P/Invoke and structs were replaced by the official
        // DDS 3.0.0 .NET binding (namespace Dds). DdsInterop.cs is vendored from
        // the DDS repository (dotnet/DdsInterop/) -- edit it there, not here.
        private static Dds.FutureTricks NewFutureTricks()
        {
            return new Dds.FutureTricks
            {
                Suit = new int[13],
                Rank = new int[13],
                EqualCards = new int[13],
                Score = new int[13],
            };
        }

        private static volatile bool _haglundInitialized = false;
        private static readonly object _haglundInitLock = new object();

        // Thread-index pool for concurrent Haglund DDS calls. At most MaxThreadIndexes
        // indices, and only those the loaded DDS accepts: see UsableThreadIndexes().
        private const int MaxThreadIndexes = 8;
        private static System.Collections.Concurrent.BlockingCollection<int> _threadIndexPool;

        // DDS's "Thread index is not 0 .. maximum" error code.
        private const int ReturnThreadIndex = -15;

        // A failed Haglund solve is scored as 0 tricks, which silently skews every
        // PIMC average (an old Linux libdds.so rejected thread indexes 1-7 with -15
        // and PIMC played on ~1/8 of its samples). Report each distinct failure
        // once on stderr so a broken native library is visible in the logs.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _reportedFailures =
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();

        private static void ReportFailure(string key, string message)
        {
            if (_reportedFailures.TryAdd(key, true))
                Console.Error.WriteLine($"BGADLL DDS warning: {message} (reported once; the solve is scored as 0 tricks)");
        }

        private static void ReportDdsError(string where, int code, int threadIndex)
        {
            byte[] text = new byte[80];
            string description;
            try
            {
                Dds.Native.ErrorMessage(code, text);
                description = Dds.DdsText.Ansi(text, 0, text.Length);
            }
            catch (Exception)
            {
                description = "unknown error";
            }
            ReportFailure($"{where}:{code}", $"{where}: SolveBoardPBN returned {code} ({description}) on thread index {threadIndex}");
        }

        private static void EnsureHaglundInitialized()
        {
            if (_haglundInitialized) return;
            lock (_haglundInitLock)
            {
                if (_haglundInitialized) return;
                Dds.Native.SetMaxThreads(MaxThreadIndexes);
                _threadIndexPool = new System.Collections.Concurrent.BlockingCollection<int>(
                    new System.Collections.Concurrent.ConcurrentQueue<int>(UsableThreadIndexes()));
                _haglundInitialized = true;
            }
        }

        /// <summary>
        /// The thread indices 0..MaxThreadIndexes-1 that the loaded DDS accepts.
        /// </summary>
        /// <remarks>
        /// Which indices are valid depends on the DDS build, so it is asked rather than
        /// assumed. Current DDS ignores thrId, and every index works. DDS 3.0.0 builds before
        /// 15eb56fd reject an index at or above their thread count: the core count, or just 1
        /// on the earliest. A rejected solve returns -15 and was scored as 0 tricks, so on a
        /// 4-core machine half of PIMC's samples counted as 0 tricks. GetDDSInfo's NoOfThreads
        /// cannot be used instead: current DDS reports 1 there although it accepts any index.
        /// Each index is tried once on a one-card ending.
        /// </remarks>
        private static List<int> UsableThreadIndexes()
        {
            var usable = new List<int>();
            for (int index = 0; index < MaxThreadIndexes; index++)
            {
                var deal = new Dds.DealPbn
                {
                    Trump = 4,      // notrump
                    First = 0,      // North leads
                    CurrentTrickSuit = new int[3],
                    CurrentTrickRank = new int[3],
                    RemainCards = "N:A... K... Q... J...",
                };
                var ft = NewFutureTricks();
                int result = Dds.Native.SolveBoardPBN(deal, -1, 1, 1, ref ft, index);
                if (result == ReturnThreadIndex)
                    continue;
                if (result != 1)
                    ReportDdsError("thread index probe", result, index);
                usable.Add(index);
            }
            if (usable.Count == 0)
            {
                // Nothing accepted: keep index 0 so solves still run and report their errors.
                usable.Add(0);
            }
            if (usable.Count < MaxThreadIndexes)
                Console.Error.WriteLine($"BGADLL DDS: this DDS accepts {usable.Count} of {MaxThreadIndexes} thread indices; at most {usable.Count} solves run at once");
            return usable;
        }

        // ===== State =====
        // bcalcdds state
        private IntPtr solver = IntPtr.Zero;

        // Haglund state: we track the original PBN hands and any executed cards
        // so we can rebuild the position for each SolveBoardPBN call
        private string _handsNESW;     // Original hands in "N E S W" format (SHDC per hand)
        private Trump _trump;
        private Player _leader;
        private List<string> _executedCards; // Cards played via Execute(), format "RS" (e.g., "AH")
        private Dds.FutureTricks _haglundFt; // solutions=3 solve of the current position
        private bool _haglundSolved;         // _haglundFt is valid until the next Execute()

        // ===== Constructors =====
        public DDS(IntPtr solver) => this.solver = solver;

        public DDS(string hands, Trump trump, Player leader)
        {
            _trump = trump;
            _leader = leader;
            _handsNESW = hands;
            _executedCards = new List<string>();

            if (_useHaglund)
            {
                EnsureHaglundInitialized();
            }
            else
            {
                IntPtr deal = Marshal.StringToHGlobalAnsi(hands);
                IntPtr format = Marshal.StringToHGlobalAnsi("NESW");
                this.solver = bcalcDDS_new(format, deal, (Int32)trump, (Int32)leader);
            }
        }

        // Private constructor for Haglund clone
        private DDS(string hands, Trump trump, Player leader, List<string> executedCards)
        {
            _handsNESW = hands;
            _trump = trump;
            _leader = leader;
            _executedCards = new List<string>(executedCards);
        }

        // ===== Public API =====
        public IntPtr Clone()
        {
            if (!_useHaglund)
                return bcalcDDS_clone(this.solver);
            // For Haglund, Clone() is not used directly - use CloneDDS() instead
            return IntPtr.Zero;
        }

        /// <summary>
        /// Clone this DDS instance. Works for both bcalcdds and Haglund backends.
        /// Use this instead of new DDS(dds.Clone()).
        /// </summary>
        public DDS CloneDDS()
        {
            if (!_useHaglund)
                return new DDS(bcalcDDS_clone(this.solver));
            return new DDS(_handsNESW, _trump, _leader, _executedCards);
        }

        public void Delete()
        {
            if (!_useHaglund)
                bcalcDDS_delete(this.solver);
        }

        public void Execute(string commands)
        {
            if (!_useHaglund)
            {
                IntPtr cmds = Marshal.StringToHGlobalAnsi(commands);
                bcalcDDS_exec(this.solver, cmds);
                return;
            }

            _haglundSolved = false;  // the position changes, so the cached solve is stale

            // Parse commands: space-separated cards like "AH" or "AH x" or "AH KH x"
            // "x" means play cheapest available (we skip it - DDS handles optimal play)
            foreach (string token in commands.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "x" || token == "X")
                {
                    // "x" = play cheapest. We need to figure out what card that is.
                    // For now, we call SolveBoardPBN to find the optimal play.
                    // In the fusion strategy context, "x" follows a specific card lead.
                    // DDS will be called on the position after removing executed cards,
                    // so we solve to find what the next player plays.
                    string cheapest = FindCheapestCard();
                    if (cheapest != null)
                        _executedCards.Add(cheapest);
                }
                else
                {
                    _executedCards.Add(token);
                }
            }
        }

        public string LastError()
        {
            if (!_useHaglund) {
                IntPtr ptr = bcalcDDS_getLastError(this.solver);
                return Marshal.PtrToStringAnsi(ptr);
            }
            return "";
        }

        public int Tricks()
        {
            if (!_useHaglund)
                return bcalcDDS_getTricksToTake(this.solver);
            return SolveHaglund(null);
        }

        public int Tricks(string card)
        {
            if (!_useHaglund)
            {
                IntPtr move = Marshal.StringToHGlobalAnsi(card);
                return bcalcDDS_getTricksToTakeEx(this.solver, -1, move);
            }
            return SolveHaglund(card);
        }

        // ===== Haglund solver implementation =====

        /// <summary>
        /// Map BGADLL Trump enum to Haglund DDS trump encoding.
        /// BGADLL: Club=0, Diamond=1, Heart=2, Spade=3, No=4
        /// Haglund: Spade=0, Heart=1, Diamond=2, Club=3, NT=4
        /// </summary>
        private static int TrumpToDds(Trump trump)
        {
            switch (trump)
            {
                case Trump.Spade: return 0;
                case Trump.Heart: return 1;
                case Trump.Diamond: return 2;
                case Trump.Club: return 3;
                case Trump.No: return 4;
                default: return 4;
            }
        }

        /// <summary>
        /// Map BGADLL Player enum to DDS player index.
        /// Both use: North=0, East=1, South=2, West=3
        /// </summary>
        private static int PlayerToDds(Player player) => (int)player;

        /// <summary>
        /// Convert card string "RS" (rank+suit) to DDS suit index.
        /// Card format: first char = rank (A,K,Q,J,T,9..2), second char = suit (S,H,D,C)
        /// DDS suits: S=0, H=1, D=2, C=3
        /// </summary>
        private static int CardToSuit(string card)
        {
            if (card.Length < 2) return 0;
            switch (card[1])
            {
                case 'S': return 0;
                case 'H': return 1;
                case 'D': return 2;
                case 'C': return 3;
                default: return 0;
            }
        }

        /// <summary>
        /// Convert card string "RS" to DDS rank value (2-14).
        /// </summary>
        private static int CardToRank(string card)
        {
            if (card.Length < 1) return 0;
            switch (card[0])
            {
                case '2': return 2; case '3': return 3; case '4': return 4; case '5': return 5;
                case '6': return 6; case '7': return 7; case '8': return 8; case '9': return 9;
                case 'T': return 10; case 'J': return 11; case 'Q': return 12; case 'K': return 13; case 'A': return 14;
                default: return 0;
            }
        }

        /// <summary>
        /// Convert rank value (2-14) to character.
        /// </summary>
        private static char RankToChar(int rank)
        {
            switch (rank)
            {
                case 2: return '2'; case 3: return '3'; case 4: return '4'; case 5: return '5';
                case 6: return '6'; case 7: return '7'; case 8: return '8'; case 9: return '9';
                case 10: return 'T'; case 11: return 'J'; case 12: return 'Q'; case 13: return 'K'; case 14: return 'A';
                default: return '?';
            }
        }

        /// <summary>
        /// Convert DDS suit index (0-3) to suit character.
        /// </summary>
        private static char SuitToChar(int suit)
        {
            switch (suit)
            {
                case 0: return 'S'; case 1: return 'H'; case 2: return 'D'; case 3: return 'C';
                default: return '?';
            }
        }

        /// <summary>
        /// Calculate who leads the current trick after replaying all played cards.
        /// Returns DDS player index (0-3).
        /// </summary>
        private int CalculateCurrentLeader(List<string> allPlayedCards = null)
        {
            var cards = allPlayedCards ?? _executedCards;
            int currentLeader = PlayerToDds(_leader);
            int ddsTrump = TrumpToDds(_trump);
            int completeTricks = cards.Count / 4;

            for (int trick = 0; trick < completeTricks; trick++)
            {
                int start = trick * 4;
                int leadSuit = CardToSuit(cards[start]);
                int winnerOffset = 0, winnerPriority = -1, winnerRank = -1;

                for (int i = 0; i < 4; i++)
                {
                    string card = cards[start + i];
                    int suit = CardToSuit(card);
                    int rank = CardToRank(card);
                    int priority = (suit == ddsTrump && ddsTrump < 4) ? 2 : (suit == leadSuit) ? 1 : 0;

                    if (priority > winnerPriority || (priority == winnerPriority && rank > winnerRank))
                    {
                        winnerPriority = priority;
                        winnerRank = rank;
                        winnerOffset = i;
                    }
                }
                currentLeader = (currentLeader + winnerOffset) % 4;
            }
            return currentLeader;
        }

        /// <summary>
        /// Remove executed cards from the original PBN hands and build a new PBN string.
        /// Input format: "N E S W" (NESW order, each hand is SHDC with dots)
        /// Output format: "N:N E S W" (PBN format for Haglund's DDS)
        /// </summary>
        private string BuildPbn(string extraCard = null)
        {
            // Build set of cards to remove
            var toRemove = new HashSet<(int suit, char rank)>();
            foreach (string card in _executedCards)
            {
                if (card.Length >= 2)
                    toRemove.Add((CardToSuit(card), card[0]));
            }
            if (extraCard != null && extraCard.Length >= 2)
                toRemove.Add((CardToSuit(extraCard), extraCard[0]));

            // Parse original hands (NESW order, each is "SHDC" with dots)
            string[] handParts = _handsNESW.Split(' ');
            if (handParts.Length != 4)
                return "N:" + _handsNESW;

            // PBN suit order in hand string: S.H.D.C = DDS suits 0.1.2.3
            var sb = new StringBuilder("N:");
            for (int h = 0; h < 4; h++)
            {
                if (h > 0) sb.Append(' ');
                string[] suits = handParts[h].Split('.');
                for (int s = 0; s < 4 && s < suits.Length; s++)
                {
                    if (s > 0) sb.Append('.');
                    foreach (char c in suits[s])
                    {
                        if (!toRemove.Contains((s, c)))
                            sb.Append(c);
                    }
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Find the cheapest card the current player can play.
        /// Used for "x" command in Execute.
        /// </summary>
        private string FindCheapestCard()
        {
            int threadIndex = _threadIndexPool.Take();
            try
            {
                var deal = BuildDealPbn(null);
                var ft = NewFutureTricks();
                int result = Dds.Native.SolveBoardPBN(deal, -1, 1, 1, ref ft, threadIndex);
                if (result == 1 && ft.Cards > 0)
                {
                    // Find the cheapest card among legal moves
                    int minRank = int.MaxValue;
                    int minSuit = 0;
                    for (int i = 0; i < ft.Cards; i++)
                    {
                        if (ft.Rank[i] < minRank)
                        {
                            minRank = ft.Rank[i];
                            minSuit = ft.Suit[i];
                        }
                    }
                    return $"{RankToChar(minRank)}{SuitToChar(minSuit)}";
                }
                if (result != 1)
                    ReportDdsError("FindCheapestCard", result, threadIndex);
            }
            finally
            {
                _threadIndexPool.Add(threadIndex);
            }
            return null;
        }

        /// <summary>
        /// Build a DealPbn struct from current state.
        /// </summary>
        private Dds.DealPbn BuildDealPbn(string extraCard)
        {
            var deal = new Dds.DealPbn();
            deal.Trump = TrumpToDds(_trump);
            deal.CurrentTrickSuit = new int[3];
            deal.CurrentTrickRank = new int[3];

            // All played cards including the extra card for Tricks(card)
            var allPlayed = new List<string>(_executedCards);
            if (extraCard != null)
                allPlayed.Add(extraCard);

            // Calculate who leads using ALL played cards (including extra card).
            // This correctly determines the trick winner when the extra card completes a trick.
            deal.First = CalculateCurrentLeader(allPlayed);

            // Current trick = cards after last complete trick
            int currentTrickSize = allPlayed.Count % 4;
            int startIndex = allPlayed.Count - currentTrickSize;

            for (int i = 0; i < currentTrickSize && i < 3; i++)
            {
                string card = allPlayed[startIndex + i];
                deal.CurrentTrickSuit[i] = CardToSuit(card);
                deal.CurrentTrickRank[i] = CardToRank(card);
            }

            // Remaining cards as a PBN string (Dds.DealPbn marshals it for us).
            deal.RemainCards = BuildPbn(extraCard);

            return deal;
        }

        /// <summary>
        /// Solve using Haglund's SolveBoardPBN.
        /// Evaluates a specific card as a move by the player currently on turn and
        /// returns the trick count for THAT player's side -- the same reference
        /// bcalcdds.getTricksToTakeEx uses (the side choosing the card).
        /// </summary>
        /// <remarks>
        /// NOTE: the previous implementation appended <paramref name="card"/> to the
        /// played list and re-solved from the *next* leader, returning that leader's
        /// side's tricks (<c>ft.Score[0]</c>). When the card completed a trick won by
        /// the opponents -- e.g. a defender discarding as 4th hand -- the reference
        /// side flipped, so the caller (PIMC/PIMCDef, which maximises this value) ended
        /// up maximising the OPPONENTS' tricks. That is the "strange discard" bug
        /// (defender threw DK because it maximised declarer's tricks). We now solve the
        /// current position (player-to-move = the chooser, in-progress trick set) once
        /// and read the score of the matching card, which is the chooser's side tricks.
        /// </remarks>
        private int SolveHaglund(string card)
        {
            // One solutions=3 solve scores every legal move, so the position is solved once
            // and every Tricks(card) for it is answered from the cached result. PIMC/PIMCDef
            // ask for each legal move in turn; solving per card multiplied the DDS work by the
            // number of legal moves (~10x slower than bcalcdds). Execute() clears the cache.
            if (!_haglundSolved)
            {
                int threadIndex = _threadIndexPool.Take();
                try
                {
                    // Current position: do NOT append the card. BuildDealPbn(null) keeps the
                    // in-progress trick (deal.First = trick leader) so the side on turn is
                    // the player choosing the card.
                    var deal = BuildDealPbn(null);
                    var solved = NewFutureTricks();
                    // solutions=3 -> return every legal move with its score so we can match `card`.
                    int result = Dds.Native.SolveBoardPBN(deal, -1, 3, 1, ref solved, threadIndex);

                    if (result != 1)
                    {
                        ReportDdsError("SolveHaglund", result, threadIndex);
                        return 0;
                    }
                    _haglundFt = solved;
                    _haglundSolved = true;
                }
                catch (Exception ex)
                {
                    ReportFailure($"SolveHaglund:{ex.GetType().Name}", $"SolveHaglund: {ex.GetType().Name}: {ex.Message}");
                    return 0;
                }
                finally
                {
                    _threadIndexPool.Add(threadIndex);
                }
            }

            try
            {
                var ft = _haglundFt;
                if (ft.Cards == 0)
                    return 0;

                if (card == null)
                {
                    // No specific card: best the side on turn can do.
                    int best = ft.Score[0];
                    for (int i = 1; i < ft.Cards; i++)
                        if (ft.Score[i] > best) best = ft.Score[i];
                    return best;
                }

                // Match the requested card. DDS collapses equal-valued cards into one
                // entry (Rank = a representative, EqualCards = bitmask of the rest),
                // so accept either the representative rank or membership in its equal set.
                int wantSuit = CardToSuit(card);
                int wantRank = CardToRank(card);
                for (int i = 0; i < ft.Cards; i++)
                {
                    if (ft.Suit[i] != wantSuit) continue;
                    if (ft.Rank[i] == wantRank || (ft.EqualCards[i] & (1 << wantRank)) != 0)
                        return ft.Score[i];
                }
                ReportFailure("SolveHaglund:missing", $"SolveHaglund: card {card} is not among the {ft.Cards} moves DDS returned");
                return 0;  // not a legal move in this position
            }
            catch (Exception ex)
            {
                ReportFailure($"SolveHaglund:{ex.GetType().Name}", $"SolveHaglund: {ex.GetType().Name}: {ex.Message}");
                return 0;
            }
        }
    }
}
