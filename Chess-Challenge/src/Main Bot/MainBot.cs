using ChessChallenge.API;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

public enum DifficultyLevel
{
    Easy,
    Medium,
    Hard,
    Expert
}

public class MainBot : IChessBot
{
    public static DifficultyLevel CURRENT_DIFFICULTY { get; set; } = DifficultyLevel.Expert;

    // Difficulty-based configuration
    struct DifficultyConfig
    {
        public int timeLimit;
        public int maxDepth;
        public int maxExtensions;
        public int maxAspirationReSearches;
        public int transpositionTableSizeMB;
        public bool useOpeningBook;
        public int openingBookDepth;
        public double bookWeightPow; // 0 = all book moves equally likely, 1 = weighted by times played
        public bool useTranspositionTable;
        public bool useNullMovePruning;
        public bool useExtensions;
        public bool useAspirationWindows;
        public bool useMoveOrdering;
        public double evaluationStrength;
        public double evaluationRandomness;
        public double firstOrderedMoveChance;
        public double maxBlunderScore;
        public bool useNNUE; // NNUE eval instead of the hand-crafted one (the eval strength/randomness knobs don't apply to it)

        public DifficultyConfig(int timeLimit, int maxDepth, int maxExtensions, int maxAspirationReSearches,
                               int ttSizeMB, bool useOpeningBook, int openingBookDepth, double bookWeightPow,
                               bool useTT, bool useNMP, bool useExt, bool useAW, bool useMO,
                               double evalStrength, double evalRandom, double firstOrderedChance, int maxBlunderScore,
                               bool useNNUE = false)
        {
            this.timeLimit = timeLimit;
            this.maxDepth = maxDepth;
            this.maxExtensions = maxExtensions;
            this.maxAspirationReSearches = maxAspirationReSearches;
            this.transpositionTableSizeMB = ttSizeMB;
            this.useOpeningBook = useOpeningBook;
            this.openingBookDepth = openingBookDepth;
            this.bookWeightPow = bookWeightPow;
            this.useTranspositionTable = useTT;
            this.useNullMovePruning = useNMP;
            this.useExtensions = useExt;
            this.useAspirationWindows = useAW;
            this.useMoveOrdering = useMO;
            this.evaluationStrength = evalStrength;
            this.evaluationRandomness = evalRandom;
            this.firstOrderedMoveChance = firstOrderedChance;
            this.maxBlunderScore = maxBlunderScore;
            this.useNNUE = useNNUE;
        }
    }

    static readonly DifficultyConfig[] difficultyConfigs = 
    {
        // Easy: Major handicaps
        new DifficultyConfig(timeLimit: 20, maxDepth: 3, maxExtensions: 0, maxAspirationReSearches: 0,
                            ttSizeMB: 0, useOpeningBook: false, openingBookDepth: 0, bookWeightPow: 0.25,
                            useTT: false, useNMP: false, useExt: false, useAW: false, useMO: true,
                            evalStrength: 0.15, evalRandom: 0.4, firstOrderedChance: 0.4, maxBlunderScore: 700),

        // Medium: Basic engine
        new DifficultyConfig(timeLimit: 50, maxDepth: 4, maxExtensions: 2, maxAspirationReSearches: 1,
                            ttSizeMB: 16, useOpeningBook: true, openingBookDepth: 3, bookWeightPow: 0.25,
                            useTT: true, useNMP: false, useExt: false, useAW: false, useMO: true,
                            evalStrength: 0.5, evalRandom: 0.25, firstOrderedChance: 0.3, maxBlunderScore: 300),

        // Hard: Good tactical engine
        new DifficultyConfig(timeLimit: 100, maxDepth: 10, maxExtensions: 4, maxAspirationReSearches: 2,
                            ttSizeMB: 32, useOpeningBook: true, openingBookDepth: 10, bookWeightPow: 0.25,
                            useTT: true, useNMP: true, useExt: true, useAW: false, useMO: true,
                            evalStrength: 0.75, evalRandom: 0.15, firstOrderedChance: 0.1, maxBlunderScore: 150),

        // Expert: Full strength
        new DifficultyConfig(timeLimit: 200, maxDepth: 256, maxExtensions: 13, maxAspirationReSearches: 4,
                            ttSizeMB: 64, useOpeningBook: true, openingBookDepth: 18, bookWeightPow: 0.8,
                            useTT: true, useNMP: true, useExt: true, useAW: true, useMO: true,
                            evalStrength: 1.0, evalRandom: 0, firstOrderedChance: 0.0, maxBlunderScore: 0,
                            useNNUE: true)
    };

    // UCI option UseNNUE: lets one exe play with either eval (Expert only; the other levels always use the hand-crafted eval)
    public static bool UseNNUE { get; set; } = true;

    // Search parameters for NNUE searches (the hand-crafted eval keeps its own values).
    // Tested 2026-12-12 with fastchess at 4+0.04: together +64 Elo over NNUE v1, and in 300-game tests
    // none of RFP margin 60 or 100, null move without the eval condition, or the hand-crafted aspiration windows did better.
    // The qsearch margins come from measuring how much the net's eval moves after captures.
    const int NnueRfpMaxDepth = 6;          // reverse futility pruning: deepest node it applies to
    const int NnueRfpMargin = 80;           // ... prune when static eval - margin * depth >= beta
    const int NnueQsFutilityMargin = 100;   // qsearch: skip a capture if eval + captured value + margin < alpha
    const int NnueQsDeltaMargin = 1100;     // qsearch: give up if eval + margin < alpha
    const int NnueAspirationPercent = 50;   // aspiration windows at this % of the hand-crafted eval's sizes

    DifficultyConfig currentConfig;
    Random random = new Random();

    Move bestMoveThisIteration;
    Move bestMove; // Best move so far

    TranspositionTable? transpositionTable;
    MoveOrdering? moveOrdering;

    NNUEAccumulators? nnue;
    bool nnueActive; // this search evaluates with NNUE: every make/undo must go through MakeSearchMove/UndoSearchMove

    OpeningBook openingBook = new(LoadBookData());

    Stopwatch searchStopwatch;

    public const int immediateMateScore = 30000;

    int hardTimeLimit; // ms
    int softTimeLimit;
    bool useTimer;
    bool useMoveTime;
    int uciModeTimeReducion = 25;
    bool searchCanceledAfterIteration;
    bool searchCanceledImmediately;
    volatile bool stopRequested; // Set from another thread (UCI "stop")

    int positionsEvaluated;

    public Move Think(Board board, Timer timer)
    {
        // Initialize difficulty configuration
        currentConfig = difficultyConfigs[(int)CURRENT_DIFFICULTY];

        // GUI mode: think time comes from the difficulty (0 = use the match clock).
        // UCI mode: UCIEngine already set movetime/timer mode from the "go" command, so don't override it.
        if (!ChessChallenge.Application.Program.UCI_MODE)
        {
            if (currentConfig.timeLimit == 0)
            {
                SetTimerMode();
            }
            else
            {
                SetMoveTimeMode(currentConfig.timeLimit);
            }
        }
        // Book moves (if enabled for this difficulty)
        if (currentConfig.useOpeningBook && board.PlyCount <= currentConfig.openingBookDepth &&
            openingBook.TryGetBookMove(board, out string moveString, currentConfig.bookWeightPow))
        {
            if(!ChessChallenge.Application.Program.UCI_MODE) Console.WriteLine($"Book move found: {moveString}");
            return new Move(moveString, board);
        }
        
        positionsEvaluated = 0;
        bestMoveThisIteration = Move.NullMove;
        bestMove = Move.NullMove;
        searchCanceledImmediately = false;
        searchCanceledAfterIteration = false;

        // Initialize transposition table based on difficulty
        if (currentConfig.useTranspositionTable)
        {
            if (transpositionTable == null)
                transpositionTable = new TranspositionTable(currentConfig.transpositionTableSizeMB);
        }
        else
        {
            transpositionTable = null;
        }

        // Initialize move ordering based on difficulty
        if (currentConfig.useMoveOrdering)
        {
            if (moveOrdering == null)
                moveOrdering = new MoveOrdering();

            moveOrdering.ResetKillers();
            moveOrdering.DecayHistory();
        }
        else
        {
            moveOrdering = null;
        }

        // NNUE: build the accumulators for the root position (falls back to the hand-crafted eval if no network loaded)
        NNUENetwork? network = currentConfig.useNNUE && UseNNUE ? NNUE.Network : null;
        nnueActive = network != null;
        if (network != null)
        {
            nnue ??= new NNUEAccumulators();
            nnue.Refresh(board, network);
        }

        SetupTimeLimits(timer);

        searchStopwatch = Stopwatch.StartNew();
        
        // First ordered move injection for Easy level
        if (currentConfig.firstOrderedMoveChance > 0 && random.NextDouble() < currentConfig.firstOrderedMoveChance)
        {
            Span<Move> movesSpan = stackalloc Move[218];
            board.GetLegalMovesNonAlloc(ref movesSpan);
            moveOrdering?.OrderMoves(board, movesSpan, false, 0, Move.NullMove, currentConfig.evaluationStrength);

            Move firstOrderedMove = movesSpan[0];
            
            int beforeEval = Search(board, 2, -9999999, 9999999, true);
            
            MakeSearchMove(board, firstOrderedMove);
            int afterEval = Search(board, 2, -9999999, 9999999, true);
            UndoSearchMove(board, firstOrderedMove);

            if (afterEval < beforeEval - currentConfig.maxBlunderScore)
            {
                if (!ChessChallenge.Application.Program.UCI_MODE)
                    Console.WriteLine($"First ordered move loses too much eval, not doing it. Before eval: {beforeEval}, after eval: {afterEval}");
            }
            else
            {
                if (!ChessChallenge.Application.Program.UCI_MODE)
                    Console.WriteLine($"First ordered move selected: {firstOrderedMove}");
                
                return firstOrderedMove;
            }
        }
        
        int bestEval = 0;
        int depthSearched = 0;
        int totalAspirationReSearches = 0; // Track total re-searches for statistics
        int previousDepthScore = 0; // Track score stability
        
        // Iterative deepening loop
        for (int depth = 1; depth <= currentConfig.maxDepth; depth++)
        {
            // Don't start a new iteration if the soft limit is hit
            if (searchStopwatch.ElapsedMilliseconds > softTimeLimit)
            {
                break;
            }
            
            int alpha = -9999999;
            int beta = 9999999;
            
            // Adaptive aspiration window sizing based on game phase and score stability
            int aspirationDelta = 0;
            int originalAspirationDelta = 0;

            // Use aspiration windows only if enabled for this difficulty
            if (currentConfig.useAspirationWindows && depth > 4 && Math.Abs(bestEval) < 29000)
            {
                aspirationDelta = GetAdaptiveAspirationDelta(board, depth, bestEval, previousDepthScore);
                originalAspirationDelta = aspirationDelta;

                // NNUE scores move less between iterations than the hand-crafted eval's, so its windows are narrower
                if (nnueActive)
                    aspirationDelta = aspirationDelta * NnueAspirationPercent / 100;

                // aspirationDelta == 0 means disabled (late/pawn endgames): keep the full window
                if (aspirationDelta > 0)
                {
                    alpha = bestEval - aspirationDelta;
                    beta = bestEval + aspirationDelta;
                }
            }
            
            int eval = 0;
            int aspirationReSearchCount = 0;
            
            // Aspiration window loop with gradual widening
            while (true)
            {
                eval = Search(board, depth, alpha, beta, true);
                
                // If search was cancelled, break out
                if (searchCanceledImmediately)
                    break;
                
                // Check if we're within the aspiration window
                if (eval > alpha && eval < beta)
                {
                    // Success! Score is within window
                    break;
                }
                
                // Failed outside window - need to re-search with wider bounds
                aspirationReSearchCount++;
                totalAspirationReSearches++;
                
                // Prevent infinite re-searches
                if (aspirationReSearchCount >= currentConfig.maxAspirationReSearches)
                {
                    // Give up and search with full window
                    alpha = -9999999;
                    beta = 9999999;
                    eval = Search(board, depth, alpha, beta, true);
                    break;
                }
                
                // Gradual widening based on which bound failed
                if (eval <= alpha)
                {
                    // Failed low - widen alpha
                    // if (!ChessChallenge.Application.Program.UCI_MODE)
                    //     Console.WriteLine($"Aspiration fail low at depth {depth}, re-search #{aspirationReSearchCount}: score {eval} <= alpha {alpha}");
                    
                    // Exponential widening for alpha
                    // In endgames (detected by larger initial window), widen more aggressively to avoid excessive re-searches
                    int wideningFactor = (originalAspirationDelta >= 100) ? 3 : 2; // More aggressive in endgames
                    aspirationDelta = aspirationDelta * wideningFactor;
                    alpha = Math.Max(-9999999, bestEval - aspirationDelta);
                    
                    // After multiple failures, open the window completely on the failing side
                    if (aspirationReSearchCount >= 3 || aspirationDelta > 500)
                        alpha = -9999999;
                }
                else if (eval >= beta)
                {
                    // Failed high - widen beta
                    // if (!ChessChallenge.Application.Program.UCI_MODE)
                    //     Console.WriteLine($"Aspiration fail high at depth {depth}, re-search #{aspirationReSearchCount}: score {eval} >= beta {beta}");
                    
                    // Exponential widening for beta
                    // In endgames (detected by larger initial window), widen more aggressively to avoid excessive re-searches
                    int wideningFactor = (originalAspirationDelta >= 100) ? 3 : 2; // More aggressive in endgames
                    aspirationDelta = aspirationDelta * wideningFactor;
                    beta = Math.Min(9999999, bestEval + aspirationDelta);
                    
                    // After multiple failures, open the window completely on the failing side
                    if (aspirationReSearchCount >= 3 || aspirationDelta > 500)
                        beta = 9999999;
                }
                
                // Reset best move for re-search
                bestMoveThisIteration = Move.NullMove;
            }
            
            depthSearched++;
            
            // Iteration fully completed
            if (!searchCanceledImmediately)
            {
                bestMove = bestMoveThisIteration;
                previousDepthScore = bestEval; // Store for score stability tracking
                bestEval = eval;
                
                // Output UCI info for completed depth
                OutputUCIInfo(depth, eval, bestMoveThisIteration, searchStopwatch.ElapsedMilliseconds, positionsEvaluated);
                
                bestMoveThisIteration = Move.NullMove;
                
                // Stop if we found a winning checkmate for us
                if (eval > 29000)  // We're delivering mate
                {
                    break;
                }
                
                // Stop if we hit soft time limit (iteration completed)
                if (searchCanceledAfterIteration)
                {
                    break;
                }
            }
            else
            // Search cancelled mid-search (hard limit hit)
            {
                if (bestMoveThisIteration != Move.NullMove)
                {
                    // Use the best move we've found so far in this iteration
                    // This will be fine if we've at least searched one move
                    // Since our move ordering will always put the best move found so far first
                    bestMove = bestMoveThisIteration;
                    bestEval = eval;
                }
                break;
            }
        }
        
        searchStopwatch.Stop();
        if(!ChessChallenge.Application.Program.UCI_MODE)
        {
            Console.WriteLine($"Depth searched: {depthSearched}, Final move: {bestMove.ToString()}, Time took: {searchStopwatch.ElapsedMilliseconds}ms, " +
                        $"Positions evaluated: {positionsEvaluated}, Score: {bestEval}, Eval: {(nnueActive ? "NNUE" : "hand-crafted")}");
            if (totalAspirationReSearches > 0)
                Console.WriteLine($"Aspiration window re-searches: {totalAspirationReSearches}");
        }

        if (bestMove == Move.NullMove)
        {
            bestMove = board.GetLegalMoves()[0];
            if(!ChessChallenge.Application.Program.UCI_MODE) Console.WriteLine("Best move not found, using first legal move");
        }

        return bestMove;
    }
    
    public void SetMoveTimeMode(int moveTimeMs)
    {
        useMoveTime = true;
        useTimer = false;
        // To make sure we don't go past the allowed time
        hardTimeLimit = Math.Max(1, moveTimeMs - (ChessChallenge.Application.Program.UCI_MODE ? uciModeTimeReducion : 0));
    }

    public void SetTimerMode()
    {
        useMoveTime = false;
        useTimer = true;
    }

    // Thread-safe: ends the current search as soon as possible (Think still returns the best move found so far)
    public void RequestStop() => stopRequested = true;

    // Call before starting a search that may be stopped with RequestStop
    public void ResetStop() => stopRequested = false;

    // All moves made during a search go through these two, so the NNUE accumulators follow the board
    void MakeSearchMove(Board board, Move move)
    {
        if (nnueActive)
            nnue!.MakeMove(move, board.IsWhiteToMove);
        board.MakeMove(move);
    }

    void UndoSearchMove(Board board, Move move)
    {
        board.UndoMove(move);
        if (nnueActive)
            nnue!.UndoMove();
    }
    
    int Search(Board board, int depth, int alpha, int beta, bool isRoot, int numExtensions = 0, int ply = 0, bool nullMoveAllowed = true)
    {
        // Note: This implementation uses fail-hard alpha-beta (returns exact bounds)
        // Aspiration windows still work with fail-hard, we just re-search when
        // the score equals a bound rather than only when it exceeds it
        
        // Check time limit periodically (not every node to avoid overhead)
        if (positionsEvaluated % 1000 == 0)
        {
            // Hit hard limit or told to stop
            if (stopRequested || searchStopwatch.ElapsedMilliseconds > hardTimeLimit)
            {
                searchCanceledImmediately = true;
                return 0;
            }
            // Hit soft limit
            if (useTimer && searchStopwatch.ElapsedMilliseconds > softTimeLimit)
            {
                searchCanceledAfterIteration = true;
                // Don't return - let iteration complete
            }
        }
        
        if (searchCanceledImmediately)
            return 0;
        
        ulong zobristKey = board.ZobristKey;
        int originalAlpha = alpha;
        Move ttMove = Move.NullMove;

        // Use transposition table only if enabled
        if (currentConfig.useTranspositionTable && transpositionTable != null)
        {
            if (transpositionTable.ProbeEntry(zobristKey, depth, alpha, beta, out int ttValue, out ttMove))
            {
                if (!isRoot && Math.Abs(ttValue) < 29000)
                    return ttValue;
            }
        }
        
        if (board.IsInCheckmate())
        {
            positionsEvaluated++;
            // Current player is checkmated - this is bad for them
            return -immediateMateScore + depth;  // Add depth to prefer shorter mates
        }
        
        if (board.IsDraw())
        {
            positionsEvaluated++;
            return 0;
        }
        
        if (depth == 0)
        {
            return QuiescenceSearch(board, alpha, beta);
        }

        bool inCheck = board.IsInCheck();

        // NNUE searches have a cheap static eval at every node (the hand-crafted eval is too slow for this)
        int staticEval = 0;
        if (nnueActive && !isRoot && !inCheck)
        {
            staticEval = nnue!.Evaluate(board.IsWhiteToMove);

            // Reverse futility pruning: at shallow depth, if we're so far above beta that the remaining
            // plies are very unlikely to bring the score back down, fail high without searching.
            // Not in PV nodes (open window), and not near mate scores.
            bool pvNode = beta - alpha > 1;
            if (!pvNode && depth <= NnueRfpMaxDepth && Math.Abs(beta) < 29000 &&
                staticEval - NnueRfpMargin * depth >= beta)
            {
                return beta;
            }
        }

        // Null Move Pruning (only if enabled for this difficulty)
        if (currentConfig.useNullMovePruning && !isRoot && nullMoveAllowed && depth >= 3 && !inCheck &&
            beta > -29000 && // Don't null move when opponent has a forced mate
            (!nnueActive || staticEval >= beta) && // NNUE: only when we're already at or above beta
            !IsPawnEndgame(board)) // Avoid null move in pawn endgames due to zugzwang
        {
            // Make null move
            board.ForceSkipTurn();
            
            // Adaptive reduction based on depth
            int R = 2;
            if (depth >= 5) R = 3;
            if (depth >= 12) R = 6;
            
            // Search with reduced depth and null window
            // We search with -beta, -beta+1 (null window) since we only care if it fails high
            int nullScore = -Search(board, depth - R - 1, -beta, -beta + 1, false, numExtensions, ply + 1, false);
            
            // Undo null move
            board.UndoSkipTurn();
            
            // If null move failed high (opponent couldn't punish our pass), we can prune
            if (nullScore >= beta && Math.Abs(nullScore) < 29000) // Don't trust mate scores from reduced search
            {
                return beta; // Null move cutoff
            }
        }
        
        Span<Move> movesSpan = stackalloc Move[218];
        board.GetLegalMovesNonAlloc(ref movesSpan);

        // Use move ordering only if enabled
        if (currentConfig.useMoveOrdering && moveOrdering != null)
        {
            moveOrdering.OrderMoves(board, movesSpan, false, ply, ttMove, currentConfig.evaluationStrength);
        }
        
        Move bestMoveThisPosition = Move.NullMove;
        int bestScore = int.MinValue;
        bool searchedPvMove = false; // Track if we've searched at least one move with full window
        
        for (int i = 0; i < movesSpan.Length; i++)
        {
            if (searchCanceledImmediately)
                break;
            
            Move move = movesSpan[i];

            MakeSearchMove(board, move);
            
            // Extend the depth of the search in certain interesting cases (if enabled)
            int extension = 0;
            if (currentConfig.useExtensions && numExtensions < currentConfig.maxExtensions)
            {
                if (board.IsInCheck())
                {
                    extension = 1;
                }
                else if (move.MovePieceType == PieceType.Pawn && (move.TargetSquare.Rank == 6 || move.TargetSquare.Rank == 1))
                {
                    extension = 1;
                }
            }

            int score;
            int newDepth = depth - 1 + extension;
            
            // Principal Variation Search
            if (searchedPvMove)
            {
                // For all moves after the first PV move, search with null window first
                // This is a scout search to see if the move is worth investigating further
                
                // Late Move Reductions
                int reduction = 0;
                if (extension == 0 && depth >= 3 && i > 3 && !move.IsCapture && !move.IsPromotion)
                {
                    reduction = 1;
                    if (i > 6) reduction = 2;  // More aggressive for later moves
                }
                
                // Null window search (also called scout search)
                // Note: nullMoveAllowed = true for normal moves
                score = -Search(board, newDepth - reduction, -alpha - 1, -alpha, false, numExtensions + extension, ply + 1);
                
                // If the move appears to be better than alpha (and no reduction was applied OR score > alpha despite reduction)
                // we need to re-search with full window to get accurate score
                if (score > alpha && (score < beta || reduction > 0))
                {
                    // Re-search with full window and no reduction
                    score = -Search(board, newDepth, -beta, -alpha, false, numExtensions + extension, ply + 1);
                }
            }
            else
            {
                // First move or PV node - search with full window
                score = -Search(board, newDepth, -beta, -alpha, false, numExtensions + extension, ply + 1);
                searchedPvMove = true;
            }
            
            UndoSearchMove(board, move);

            if (searchCanceledImmediately)
                break;
            
            if (score > bestScore)
            {
                bestScore = score;
                bestMoveThisPosition = move;
            }
            
            if (score >= beta) // fail-high cutoff
            {
                if (currentConfig.useMoveOrdering && moveOrdering != null && move.CapturePieceType == PieceType.None && !move.IsPromotion)
                {
                    // Record as killer move
                    if (!isRoot)
                        moveOrdering.AddKiller(ply, move);

                    // Update history heuristic
                    int historyScore = depth * depth;
                    int colorIndex = board.IsWhiteToMove ? 0 : 1;
                    moveOrdering.history[colorIndex, move.StartSquare.Index, move.TargetSquare.Index] += historyScore;
                }

                // Store in transposition table if enabled
                if (currentConfig.useTranspositionTable && transpositionTable != null)
                {
                    transpositionTable.StoreEntry(zobristKey, beta, depth, NodeType.LowerBound, bestMoveThisPosition);
                }
                return beta; // fail-hard
            }

            if (score > alpha)
            {
                alpha = score;
                searchedPvMove = true; // We found a new best move, so this becomes our PV
            }
        }
        
        // Only store in TT if search wasn't interrupted and TT is enabled
        if (!searchCanceledImmediately)
        {
            if (currentConfig.useTranspositionTable && transpositionTable != null)
            {
                NodeType nodeType = bestScore <= originalAlpha ? NodeType.UpperBound :
                                   bestScore >= beta ? NodeType.LowerBound : NodeType.Exact;

                transpositionTable.StoreEntry(zobristKey, bestScore, depth, nodeType, bestMoveThisPosition);
            }

            if (isRoot)
                bestMoveThisIteration = bestMoveThisPosition;
        }
            
        return bestScore;
    }
    
    int QuiescenceSearch(Board board, int alpha, int beta)
    {
        // Check if search was canceled (time ran out)
        if (searchCanceledImmediately)
            return 0;  // Or return current evaluation
    
        // Periodic time check (less frequent than main search since qsearch is faster)
        if (positionsEvaluated % 1500 == 0 && (stopRequested || searchStopwatch.ElapsedMilliseconds > hardTimeLimit))
        {
            searchCanceledImmediately = true;
            return 0;
        }
        
        if (board.IsInCheckmate())
        {
            // Current player is checkmated - return negative
            return -immediateMateScore;
        }
        
        if (board.IsDraw())
        {
            return 0;
        }
        
        positionsEvaluated++;
        int evaluation = nnueActive
            ? nnue!.Evaluate(board.IsWhiteToMove)
            : Evaluation.Evaluate(board, currentConfig.evaluationStrength, currentConfig.evaluationRandomness);
        
        if (evaluation >= beta)
            return beta;
        
        // Delta Pruning
        // If we're so far below alpha that even capturing the queen won't help, we can prune
        // This is the maximum material we could possibly gain from a single capture
        // Queen value. NNUE values a queen higher (about 960) and its eval moves more after captures, so it needs more room.
        int deltaMargin = nnueActive ? NnueQsDeltaMargin : 900;
        
        if (evaluation < alpha - deltaMargin)
        {
            // We're so far behind that no single capture can help
            // Unless we're in check (then we must search all moves)
            if (!board.IsInCheck())
            {
                return alpha; // Fail-low, return alpha
            }
        }
        
        alpha = Math.Max(alpha, evaluation);
        
        Span<Move> capturesSpan = stackalloc Move[218];
        board.GetLegalMovesNonAlloc(ref capturesSpan, true);

        // Use move ordering only if enabled
        if (currentConfig.useMoveOrdering && moveOrdering != null)
        {
            moveOrdering.OrderMoves(board, capturesSpan, true, 0, Move.NullMove, currentConfig.evaluationStrength);
        }
        
        foreach (Move capture in capturesSpan)
        {
            // Check cancellation before making a move
            if (searchCanceledImmediately)
                return evaluation;  // Return static eval when canceled
            
            // Futility Pruning (more granular delta pruning per move)
            // Skip captures that can't possibly raise alpha
            if (!board.IsInCheck() && !capture.IsPromotion)
            {
                // Estimate the maximum gain from this capture
                int capturedPieceValue = 0;
                if (capture.CapturePieceType != PieceType.None)
                {
                    capturedPieceValue = Evaluation.PieceValues[(int)capture.CapturePieceType];
                }
                
                // Add a small margin for positional gains
                int futilityMargin = nnueActive ? NnueQsFutilityMargin : 50;
                
                // If even after capturing this piece we're still below alpha minus margin, skip it
                if (evaluation + capturedPieceValue + futilityMargin < alpha)
                {
                    continue; // Skip this capture, it won't help
                }
            }
            
            MakeSearchMove(board, capture);
            int value = -QuiescenceSearch(board, -beta, -alpha);
            UndoSearchMove(board, capture);
            
            // Check cancellation after recursive call
            if (searchCanceledImmediately)
                return evaluation;  // Return static eval when canceled
            
            if (value >= beta)
                return beta;
            
            alpha = Math.Max(alpha, value);
        }
        
        return alpha;
    }
    
    private int GetAdaptiveAspirationDelta(Board board, int depth, int currentScore, int previousScore)
    {
        // Count each piece type using bitboard operations
        ulong queens = board.GetPieceBitboard(PieceType.Queen, true) | board.GetPieceBitboard(PieceType.Queen, false);
        ulong rooks = board.GetPieceBitboard(PieceType.Rook, true) | board.GetPieceBitboard(PieceType.Rook, false);
        ulong bishops = board.GetPieceBitboard(PieceType.Bishop, true) | board.GetPieceBitboard(PieceType.Bishop, false);
        ulong knights = board.GetPieceBitboard(PieceType.Knight, true) | board.GetPieceBitboard(PieceType.Knight, false);
    
        // Use BitboardHelper to count bits (population count)
        int queenCount = BitboardHelper.GetNumberOfSetBits(queens);
        int rookCount = BitboardHelper.GetNumberOfSetBits(rooks);
        int bishopCount = BitboardHelper.GetNumberOfSetBits(bishops);
        int knightCount = BitboardHelper.GetNumberOfSetBits(knights);
    
        int minorPieces = bishopCount + knightCount;
        int totalMaterial = queenCount * 900 + rookCount * 500 + minorPieces * 300;
        
        // Determine game phase
        bool isEndgame = totalMaterial < 2600; // Roughly equivalent to 2 rooks + 2 minors per side
        bool isLateEndgame = totalMaterial < 1300; // Very few pieces left
        bool isPawnEndgame = queens == 0 && rooks == 0 && minorPieces <= 1;
        
        // Calculate score volatility (how much the score changed from last iteration)
        int scoreVolatility = 0;
        if (depth > 5 && previousScore != 0)
        {
            scoreVolatility = Math.Abs(currentScore - previousScore);
        }
        
        // Determine aspiration window size
        int aspirationDelta;
        
        if (isPawnEndgame || isLateEndgame)
        {
            // Very wide window or disable aspiration in pure pawn/late endgames
            // These positions are extremely volatile (passed pawns, promotion tactics)
            if (totalMaterial < 1000 || IsPawnEndgame(board))
            {
                // Disable aspiration windows in very late endgames
                aspirationDelta = 0; // 0 means disabled
            }
            else
            {
                aspirationDelta = 200; // Very wide window (2 pawns)
            }
        }
        else if (isEndgame)
        {
            // Wider window in endgames
            aspirationDelta = 120; // 1 pawn
            
            // Further adjust based on score volatility
            if (scoreVolatility > 150)
            {
                aspirationDelta = 150; // Even wider if scores are jumping around
            }
        }
        else
        {
            // Opening/Middlegame - use tighter windows
            aspirationDelta = 50;
            
            // Slightly widen if we're seeing volatility even in middlegame
            if (scoreVolatility > 100)
            {
                aspirationDelta = 85;
            }
        }
        
        // Special case: if we're close to mate scores, use wider windows
        // as tactics become more critical
        if (Math.Abs(currentScore) > 1000) // Getting close to mate territory
        {
            aspirationDelta = Math.Max(aspirationDelta, 150);
        }
        
        return aspirationDelta;
    }
    
    private bool IsPawnEndgame(Board board)
    {
        ulong pawns = board.GetPieceBitboard(PieceType.Pawn, true) | board.GetPieceBitboard(PieceType.Pawn, false);
        return BitboardHelper.GetNumberOfSetBits(board.AllPiecesBitboard) ==
               BitboardHelper.GetNumberOfSetBits(pawns) + 2;
    }


    private void SetupTimeLimits(Timer timer)
    {
        // Set time limit based on timer mode
        if (useMoveTime) {
            // hardTimeLimit is already set correctly for movetime mode
            
            softTimeLimit = hardTimeLimit;
        } else if (useTimer) {
            int myTimeRemainingMs = timer.MillisecondsRemaining;
            int myIncrementMs = timer.IncrementMilliseconds;
            
            // Get a fraction of remaining time to use for current move
            double thinkTimeMs = myTimeRemainingMs / 40.0;
            // Clamp think time
            thinkTimeMs = Math.Min(5000, thinkTimeMs);
            // Add increment
            if (myTimeRemainingMs > myIncrementMs * 2) {
                thinkTimeMs += myIncrementMs * 0.8;
            }

            double minThinkTime = Math.Min(50, myTimeRemainingMs * 0.25);
            softTimeLimit = (int) Math.Ceiling(Math.Max(minThinkTime, thinkTimeMs));
            
            // To make sure we don't go past the allowed time
            softTimeLimit -= (ChessChallenge.Application.Program.UCI_MODE ? uciModeTimeReducion : 0);

            // Allow the bot to go a bit past the soft limit to finish the iteration
            // Base extension: 30% of soft limit, but scale down under time pressure
            double extensionPercent;
            if (myTimeRemainingMs < 5000) {
                extensionPercent = 0.1;  // 10% when very low on time
            } else if (myTimeRemainingMs < 30000) {
                extensionPercent = 0.2;  // 20% when moderately low
            } else {
                extensionPercent = 0.3;  // 30% when comfortable on time
            }
    
            int extension = (int)(softTimeLimit * extensionPercent);
    
            // Cap extension at 500ms max and ensure minimum 25ms
            extension = Math.Clamp(extension, 25, 500);
    
            // Make sure we don't exceed remaining time minus safety buffer
            int safetyBuffer = Math.Max(50, myTimeRemainingMs / 20);
            int maxAllowedTime = myTimeRemainingMs - safetyBuffer;
    
            hardTimeLimit = Math.Min(softTimeLimit + extension, maxAllowedTime);
    
            // Ensure hard limit is at least slightly higher than soft
            hardTimeLimit = Math.Max(hardTimeLimit, softTimeLimit + 10);
        }
    }
    
    private void OutputUCIInfo(int depth, int score, Move bestMove, long timeMs, int nodes)
    {
        if (!ChessChallenge.Application.Program.UCI_MODE) return;
        
        // Calculate nodes per second
        long nps = timeMs > 0 ? ((long)nodes * 1000) / timeMs : 0; // long: nodes * 1000 overflows int past ~2.1M nodes
        
        // Convert score to centipawns for UCI
        int centipawnScore = score;
        
        // Handle mate scores
        string scoreString;
        if (Math.Abs(score) > 29000)
        {
            int mateDistance = (immediateMateScore - Math.Abs(score));
            if (score > 0)
                scoreString = $"mate {mateDistance}";
            else
                scoreString = $"mate -{mateDistance}";
        }
        else
        {
            scoreString = $"cp {centipawnScore}";
        }
        
        Console.WriteLine($"info depth {depth} score {scoreString} time {timeMs} nodes {nodes} nps {nps} pv {bestMove}");
    }
    
    private static string LoadBookData()
    {
        // Try external file first (for development/customization)
        try
        {
            string filePath = Path.Combine(ChessChallenge.Application.FileHelper.GetResourcePath(), "Book.txt");
            if (File.Exists(filePath))
            {
                return File.ReadAllText(filePath);
            }
        }
        catch
        {
            // Fall through to embedded resource
        }
        
        // Fall back to embedded resource
        return LoadEmbeddedBookData();
    }
    
    private static string LoadEmbeddedBookData()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("Chess_Challenge.resources.Book.txt");
        if (stream == null)
        {
            throw new FileNotFoundException("Book.txt not found as embedded resource or external file");
        }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}