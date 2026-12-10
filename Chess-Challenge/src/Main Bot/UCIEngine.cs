using ChessChallenge.API;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

public class UCIEngine
{
    private MainBot bot;
    private Board board;
    private Thread? searchThread;
    // Signalled by "stop"; an infinite search waits on it before reporting its move
    private ManualResetEventSlim stopSignal = new(false);

    public UCIEngine()
    {
        // UCI always plays at full strength
        MainBot.CURRENT_DIFFICULTY = DifficultyLevel.Expert;
        bot = new MainBot();
        board = Board.CreateBoardFromFEN("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1");
    }
    
    public void Run()
    {
        Console.WriteLine("ChessBot UCI Engine by Thomas Fang");
        
        string input;
        while ((input = Console.ReadLine()) != null)
        {
            ProcessCommand(input.Trim());
        }
    }
    
    private void ProcessCommand(string command)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        
        string cmd = parts[0].ToLower();
        
        switch (cmd)
        {
            case "uci":
                HandleUCI();
                break;
                
            case "isready":
                Console.WriteLine("readyok");
                break;
                
            case "ucinewgame":
                HandleNewGame();
                break;
                
            case "position":
                HandlePosition(parts);
                break;
                
            case "go":
                HandleGo(parts);
                break;
                
            case "stop":
                HandleStop();
                break;
                
            case "quit":
                HandleQuit();
                return;
                
            case "setoption":
                // Handle UCI options if needed
                break;
                
            default:
                // Unknown command, ignore
                break;
        }
    }
    
    private void HandleUCI()
    {
        Console.WriteLine("id name ChessBot");
        Console.WriteLine("id author Thomas Fang");
        Console.WriteLine("uciok");
    }
    
    private void HandleNewGame()
    {
        HandleStop();
        board = Board.CreateBoardFromFEN("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1");
        bot = new MainBot();
    }
    
    private void HandlePosition(string[] parts)
    {
        if (parts.Length < 2) return;
        
        if (parts[1] == "startpos")
        {
            board = Board.CreateBoardFromFEN("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1");
            
            // Apply moves if any
            int movesIndex = Array.IndexOf(parts, "moves");
            if (movesIndex != -1 && movesIndex + 1 < parts.Length)
            {
                for (int i = movesIndex + 1; i < parts.Length; i++)
                {
                    try
                    {
                        Move move = new Move(parts[i], board);
                        
                        board.MakeMove(move);
                    }
                    catch
                    {
                        // Invalid move, ignore
                    }
                }
            }
        }
        else if (parts[1] == "fen" && parts.Length >= 8)
        {
            // Reconstruct FEN string
            string fen = string.Join(" ", parts, 2, 6);
            try
            {
                board = Board.CreateBoardFromFEN(fen);
                
                // Apply moves if any
                int movesIndex = Array.IndexOf(parts, "moves");
                if (movesIndex != -1 && movesIndex + 1 < parts.Length)
                {
                    for (int i = movesIndex + 1; i < parts.Length; i++)
                    {
                        try
                        {
                            Move move = new Move(parts[i], board);
                            
                            board.MakeMove(move);
                        }
                        catch
                        {
                            // Invalid move, ignore
                        }
                    }
                }
            }
            catch
            {
                // Invalid FEN, ignore
            }
        }
    }
    
    private void HandleGo(string[] parts)
    {
        // A new "go" while still searching: finish the old search first
        HandleStop();

        // Parse time controls
        int? moveTime = null;
        int? whiteTime = null;
        int? blackTime = null;
        int? whiteIncrement = null;
        int? blackIncrement = null;
        bool infinite = false;

        for (int i = 1; i < parts.Length; i++)
        {
            switch (parts[i].ToLower())
            {
                case "wtime":
                    whiteTime = ReadInt(parts, i + 1) ?? whiteTime;
                    break;

                case "btime":
                    blackTime = ReadInt(parts, i + 1) ?? blackTime;
                    break;

                case "winc":
                    whiteIncrement = ReadInt(parts, i + 1) ?? whiteIncrement;
                    break;

                case "binc":
                    blackIncrement = ReadInt(parts, i + 1) ?? blackIncrement;
                    break;

                case "movetime":
                    moveTime = ReadInt(parts, i + 1) ?? moveTime;
                    break;

                case "infinite":
                    infinite = true;
                    break;

                case "depth":
                    // Depth limit not implemented in MainBot
                    break;
            }
        }

        StartSearch(moveTime, whiteTime, blackTime, whiteIncrement, blackIncrement, infinite);
    }

    private static int? ReadInt(string[] parts, int index)
    {
        return index < parts.Length && int.TryParse(parts[index], out int value) ? value : null;
    }

    private void StartSearch(int? moveTime, int? whiteTime, int? blackTime, int? whiteIncrement, int? blackIncrement, bool infinite)
    {
        // Capture the position and bot so later "position"/"ucinewgame" commands can't change them mid-search
        Board searchBoard = board;
        MainBot searchBot = bot;

        stopSignal.Reset();
        searchBot.ResetStop();

        searchThread = new Thread(() =>
        {
            Move result = Move.NullMove;
            try
            {
                ChessChallenge.API.Timer timer;

                if (infinite)
                {
                    // Search until "stop"
                    timer = new ChessChallenge.API.Timer(int.MaxValue);
                    searchBot.SetMoveTimeMode(int.MaxValue);
                }
                else if (moveTime.HasValue)
                {
                    // Use exact movetime when provided
                    timer = new ChessChallenge.API.Timer(moveTime.Value);
                    searchBot.SetMoveTimeMode(moveTime.Value);
                }
                else
                {
                    // Use wtime/btime with MainBot's time calculation
                    bool isWhite = searchBoard.IsWhiteToMove;
                    int myTime = isWhite ? (whiteTime ?? 5000) : (blackTime ?? 5000);
                    int opponentTime = isWhite ? (blackTime ?? 5000) : (whiteTime ?? 5000);
                    int myIncrement = isWhite ? (whiteIncrement ?? 0) : (blackIncrement ?? 0);

                    timer = new ChessChallenge.API.Timer(myTime, opponentTime, myTime, myIncrement);
                    searchBot.SetTimerMode();
                }

                result = searchBot.Think(searchBoard, timer);

                // UCI: in infinite mode the move must not be reported until the GUI sends "stop"
                // (the search can end early, e.g. after finding a mate)
                if (infinite)
                {
                    stopSignal.Wait();
                }
            }
            catch (Exception)
            {
                // Fall through to the legal-move fallback below
            }

            if (result.IsNull)
            {
                // If search failed, play any legal move
                Move[] legalMoves = searchBoard.GetLegalMoves();
                Console.WriteLine(legalMoves.Length > 0 ? $"bestmove {legalMoves[0]}" : "bestmove 0000");
            }
            else
            {
                Console.WriteLine($"bestmove {result}");
            }
        });

        searchThread.Start();
    }

    // Ends the current search (if any) and waits for the search thread to report its bestmove
    private void HandleStop()
    {
        if (searchThread == null || !searchThread.IsAlive)
            return;

        bot.RequestStop();
        stopSignal.Set();
        searchThread.Join();
    }
    
    private void HandleQuit()
    {
        HandleStop();
        Environment.Exit(0);
    }
}