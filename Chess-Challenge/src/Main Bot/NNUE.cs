using ChessChallenge.API;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

// NNUE evaluation: a (768 -> 256)x2 -> 1 network with SCReLU activation, trained with bullet
// (tools/NNUE-trainer) on Stockfish-scored positions. resources/nnue.bin is the trainer's quantised.bin
// (currently checkpoint chessbot-768x256-40), embedded in the exe.
//
// Inputs: one feature per (piece colour, piece type, square), seen from each side's point of view.
// Each side has an accumulator: the hidden layer's 256 sums before activation. A move changes at most
// four features, so the search updates the accumulators incrementally instead of rebuilding them.

/// <summary>
/// A network's weights, as written by bullet's quantised.bin. Read-only, so all searches can share one.
/// </summary>
public sealed class NNUENetwork
{
    public const int InputSize = 768;
    public const int HiddenSize = 256;
    public const int QA = 255; // quantisation of the first layer, and the activation's upper clamp
    public const int QB = 64;  // quantisation of the output layer's weights

    // The net outputs a win-probability logit (it was trained on sigmoid(Stockfish score / 278)).
    // This converts the logit to the engine's centipawns. 94 was fitted so that removing a piece changes
    // the NNUE eval by about Evaluation.PieceValues (pawn 112, knight 280, bishop 323, rook 444, queen 962
    // at this scale), which keeps the search's material-based margins (delta pruning, futility,
    // aspiration windows) meaningful.
    public const int OutputScale = 94;

    // File layout: l0w (768 x 256, feature-major), l0b (256), l1w (512), l1b (1), all little-endian i16,
    // then zero padding up to a multiple of 64 bytes.
    const int WeightCount = InputSize * HiddenSize + HiddenSize + 2 * HiddenSize + 1;
    const int DataBytes = WeightCount * sizeof(short);
    const int FileBytes = (DataBytes + 63) / 64 * 64;

    /// <summary>Feature f's weights are [f * HiddenSize, (f + 1) * HiddenSize).</summary>
    public readonly short[] FeatureWeights = new short[InputSize * HiddenSize];
    public readonly short[] FeatureBiases = new short[HiddenSize];
    /// <summary>[0, 256) for the side to move's accumulator, [256, 512) for the other side's.</summary>
    public readonly short[] OutputWeights = new short[2 * HiddenSize];
    public readonly short OutputBias;
    public readonly string Name;

    /// <summary>
    /// The AVX2 output path multiplies the activation (at most 255) by the weight in 16 bits,
    /// which only fits when every output weight is in [-128, 128]. bullet's default clipping guarantees it.
    /// </summary>
    public readonly bool OutputWeightsFitAvx2Path;

    public NNUENetwork(ReadOnlySpan<byte> data, string name)
    {
        if (data.Length < DataBytes || data.Length > FileBytes)
        {
            throw new InvalidDataException($"{name} is {data.Length:N0} bytes, expected {FileBytes:N0} " +
                                           $"for a ({InputSize} -> {HiddenSize})x2 -> 1 network");
        }

        Name = name;
        int offset = 0;
        ReadShorts(data, ref offset, FeatureWeights);
        ReadShorts(data, ref offset, FeatureBiases);
        ReadShorts(data, ref offset, OutputWeights);
        OutputBias = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, sizeof(short)));

        OutputWeightsFitAvx2Path = true;
        foreach (short weight in OutputWeights)
        {
            if (weight < -128 || weight > 128)
                OutputWeightsFitAvx2Path = false;
        }
    }

    static void ReadShorts(ReadOnlySpan<byte> data, ref int offset, short[] destination)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, sizeof(short)));
            offset += sizeof(short);
        }
    }
}

/// <summary>
/// The network the engine evaluates with. Loaded from the exe on first use; UCI's EvalFile option can swap it.
/// </summary>
public static class NNUE
{
    const string EmbeddedResourceName = "Chess_Challenge.resources.nnue.bin";

    static readonly object loadLock = new();
    static volatile NNUENetwork? network;
    static volatile bool initialized;

    /// <summary>The active network, or null if none could be loaded (the engine then uses the hand-crafted eval).</summary>
    public static NNUENetwork? Network
    {
        get
        {
            if (!initialized)
            {
                lock (loadLock)
                {
                    if (!initialized)
                        LoadEmbedded();
                }
            }
            return network;
        }
    }

    /// <summary>One line saying which network is in use, or why there is none.</summary>
    public static string Status { get; private set; } = "not loaded yet";

    /// <summary>Loads the network built into the exe. On failure, keeps the current network and returns false.</summary>
    public static bool LoadEmbedded()
    {
        const string name = "nnue.bin (embedded)";
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedResourceName);
            if (stream == null)
                throw new FileNotFoundException("resources/nnue.bin is not embedded in the exe");

            using MemoryStream memory = new();
            stream.CopyTo(memory);
            return Use(new NNUENetwork(memory.ToArray(), name));
        }
        catch (Exception e)
        {
            return Fail(name, e);
        }
    }

    /// <summary>Loads a bullet quantised.bin from disk. On failure, keeps the current network and returns false.</summary>
    public static bool LoadFile(string path)
    {
        try
        {
            return Use(new NNUENetwork(File.ReadAllBytes(path), Path.GetFileName(path)));
        }
        catch (Exception e)
        {
            return Fail(path, e);
        }
    }

    static bool Use(NNUENetwork loaded)
    {
        lock (loadLock)
        {
            network = loaded;
            initialized = true;
            Status = $"using {loaded.Name}";
        }
        return true;
    }

    static bool Fail(string name, Exception e)
    {
        lock (loadLock)
        {
            initialized = true;
            NNUENetwork? current = network;
            Status = current == null
                ? $"could not load {name} ({e.Message}), using the hand-crafted eval"
                : $"could not load {name} ({e.Message}), still using {current.Name}";
        }
        return false;
    }
}

/// <summary>
/// The hidden layer's sums from both points of view, kept in step with the board during a search:
/// call Refresh at the root, MakeMove just before every board.MakeMove and UndoMove just after every board.UndoMove.
/// Null moves change no pieces, so they need no update. Not thread-safe: each search needs its own instance.
/// </summary>
public sealed class NNUEAccumulators
{
    const int H = NNUENetwork.HiddenSize;
    const int MaxEval = 20000; // keeps any NNUE score clear of the mate scores (29000+)

    NNUENetwork network = null!;

    // One accumulator per ply for each point of view: ply p uses [p * H, (p + 1) * H)
    short[] white = new short[128 * H];
    short[] black = new short[128 * H];
    int ply;

    /// <summary>Rebuilds the accumulators from the board's pieces and makes this position the bottom of the stack.</summary>
    public void Refresh(Board board, NNUENetwork net)
    {
        network = net;
        ply = 0;

        Span<short> whiteAcc = white.AsSpan(0, H);
        Span<short> blackAcc = black.AsSpan(0, H);
        net.FeatureBiases.CopyTo(whiteAcc);
        net.FeatureBiases.CopyTo(blackAcc);

        for (int pieceType = (int)PieceType.Pawn; pieceType <= (int)PieceType.King; pieceType++)
        {
            for (int colour = 0; colour < 2; colour++)
            {
                bool pieceIsWhite = colour == 0;
                ulong pieces = board.GetPieceBitboard((PieceType)pieceType, pieceIsWhite);
                while (pieces != 0)
                {
                    int square = BitboardHelper.ClearAndGetIndexOfLSB(ref pieces);
                    Add(whiteAcc, Weights(Feature(true, pieceIsWhite, pieceType, square)));
                    Add(blackAcc, Weights(Feature(false, pieceIsWhite, pieceType, square)));
                }
            }
        }
    }

    /// <summary>Updates the accumulators for a move about to be made by the side to move (white if whiteMoving).</summary>
    public void MakeMove(Move move, bool whiteMoving)
    {
        if ((ply + 2) * H > white.Length)
        {
            Array.Resize(ref white, white.Length * 2);
            Array.Resize(ref black, black.Length * 2);
        }

        ApplyMove(white, true, move, whiteMoving);
        ApplyMove(black, false, move, whiteMoving);
        ply++;
    }

    /// <summary>Goes back to the accumulators from before the last MakeMove.</summary>
    public void UndoMove() => ply--;

    /// <summary>Static evaluation in centipawns, from the side to move's point of view.</summary>
    public int Evaluate(bool whiteToMove)
    {
        ReadOnlySpan<short> us = Current(whiteToMove ? white : black);
        ReadOnlySpan<short> them = Current(whiteToMove ? black : white);
        ReadOnlySpan<short> outputWeights = network.OutputWeights;

        bool avx2 = Avx2.IsSupported && network.OutputWeightsFitAvx2Path;
        long sum = SCReLUDot(us, outputWeights.Slice(0, H), avx2) + SCReLUDot(them, outputWeights.Slice(H, H), avx2);

        // Same integer steps as bullet's reference inference (division truncates toward zero in both)
        long output = sum / NNUENetwork.QA + network.OutputBias;
        long eval = output * NNUENetwork.OutputScale / (NNUENetwork.QA * NNUENetwork.QB);
        return (int)Math.Clamp(eval, -MaxEval, MaxEval);
    }

    /// <summary>
    /// Debug check for the incremental updates: plays every move sequence up to depth plies from the board's position,
    /// and at each position compares the incrementally updated accumulators with ones rebuilt from scratch.
    /// The board is left as it was.
    /// </summary>
    public static (int positions, int mismatches) VerifyIncrementalUpdates(Board board, NNUENetwork net, int depth)
    {
        NNUEAccumulators incremental = new();
        NNUEAccumulators rebuilt = new();
        incremental.Refresh(board, net);
        int positions = 0;
        int mismatches = 0;
        Walk(depth);
        return (positions, mismatches);

        void Walk(int pliesLeft)
        {
            rebuilt.Refresh(board, net);
            positions++;
            if (!incremental.Current(incremental.white).SequenceEqual(rebuilt.Current(rebuilt.white)) ||
                !incremental.Current(incremental.black).SequenceEqual(rebuilt.Current(rebuilt.black)))
            {
                mismatches++;
            }

            if (pliesLeft == 0)
                return;

            foreach (Move move in board.GetLegalMoves())
            {
                incremental.MakeMove(move, board.IsWhiteToMove);
                board.MakeMove(move);
                Walk(pliesLeft - 1);
                board.UndoMove(move);
                incremental.UndoMove();
            }
        }
    }

    // Writes the accumulator for ply + 1 (one point of view) from the one for ply
    void ApplyMove(short[] accumulators, bool perspectiveWhite, Move move, bool whiteMoving)
    {
        ReadOnlySpan<short> before = accumulators.AsSpan(ply * H, H);
        Span<short> after = accumulators.AsSpan((ply + 1) * H, H);

        int from = move.StartSquare.Index;
        int to = move.TargetSquare.Index;
        int movedPiece = (int)move.MovePieceType;
        int placedPiece = move.IsPromotion ? (int)move.PromotionPieceType : movedPiece;

        ReadOnlySpan<short> removeMoved = Weights(Feature(perspectiveWhite, whiteMoving, movedPiece, from));
        ReadOnlySpan<short> addPlaced = Weights(Feature(perspectiveWhite, whiteMoving, placedPiece, to));

        if (move.IsCastles)
        {
            // The move's target is the king's square (g- or c-file); the rook jumps to the other side of it
            bool kingside = (to & 7) == 6;
            int rookFrom = kingside ? to + 1 : to - 2;
            int rookTo = kingside ? to - 1 : to + 1;
            SubSubAddAdd(before, after,
                removeMoved, Weights(Feature(perspectiveWhite, whiteMoving, (int)PieceType.Rook, rookFrom)),
                addPlaced, Weights(Feature(perspectiveWhite, whiteMoving, (int)PieceType.Rook, rookTo)));
        }
        else if (move.IsCapture)
        {
            // En passant removes the pawn behind the target square
            int capturedSquare = move.IsEnPassant ? (whiteMoving ? to - 8 : to + 8) : to;
            ReadOnlySpan<short> removeCaptured = Weights(Feature(perspectiveWhite, !whiteMoving, (int)move.CapturePieceType, capturedSquare));
            SubSubAdd(before, after, removeMoved, removeCaptured, addPlaced);
        }
        else
        {
            SubAdd(before, after, removeMoved, addPlaced);
        }
    }

    // bullet's Chess768 input: pieces of the perspective's own colour first, and black's view is the board flipped vertically.
    // pieceType is a PieceType value, 1 (pawn) to 6 (king).
    static int Feature(bool perspectiveWhite, bool pieceWhite, int pieceType, int square)
    {
        int colourOffset = perspectiveWhite == pieceWhite ? 0 : 384;
        int relativeSquare = perspectiveWhite ? square : square ^ 56;
        return colourOffset + 64 * (pieceType - 1) + relativeSquare;
    }

    ReadOnlySpan<short> Weights(int feature) => network.FeatureWeights.AsSpan(feature * H, H);

    ReadOnlySpan<short> Current(short[] accumulators) => accumulators.AsSpan(ply * H, H);

    // Sum over i of clamp(x[i], 0, QA)^2 * w[i]
    static long SCReLUDot(ReadOnlySpan<short> inputs, ReadOnlySpan<short> weights, bool avx2)
    {
        if (avx2)
        {
            ref short input = ref MemoryMarshal.GetReference(inputs);
            ref short weight = ref MemoryMarshal.GetReference(weights);
            Vector256<short> max = Vector256.Create((short)NNUENetwork.QA);
            Vector256<int> total = Vector256<int>.Zero;

            for (int i = 0; i < H; i += Vector256<short>.Count)
            {
                Vector256<short> x = Vector256.LoadUnsafe(ref input, (nuint)i);
                x = Vector256.Min(Vector256.Max(x, Vector256<short>.Zero), max);
                // x * w fits in 16 bits (|w| <= 128), then multiplying by x again and adding pairs widens to 32 bits.
                // Each 32-bit lane collects 16 products of at most 255 * 255 * 128, so it can't overflow.
                Vector256<short> xw = x * Vector256.LoadUnsafe(ref weight, (nuint)i);
                total += Avx2.MultiplyAddAdjacent(xw, x);
            }

            return Vector256.Sum(Vector256.WidenLower(total)) + Vector256.Sum(Vector256.WidenUpper(total));
        }

        long sum = 0;
        for (int i = 0; i < H; i++)
        {
            int x = Math.Clamp((int)inputs[i], 0, NNUENetwork.QA);
            sum += (long)(x * x) * weights[i];
        }
        return sum;
    }

    static void Add(Span<short> accumulator, ReadOnlySpan<short> add)
    {
        Span<Vector<short>> acc = MemoryMarshal.Cast<short, Vector<short>>(accumulator);
        ReadOnlySpan<Vector<short>> a = MemoryMarshal.Cast<short, Vector<short>>(add);
        for (int i = 0; i < acc.Length; i++)
            acc[i] += a[i];
    }

    static void SubAdd(ReadOnlySpan<short> before, Span<short> after, ReadOnlySpan<short> sub, ReadOnlySpan<short> add)
    {
        ReadOnlySpan<Vector<short>> src = MemoryMarshal.Cast<short, Vector<short>>(before);
        Span<Vector<short>> dst = MemoryMarshal.Cast<short, Vector<short>>(after);
        ReadOnlySpan<Vector<short>> s = MemoryMarshal.Cast<short, Vector<short>>(sub);
        ReadOnlySpan<Vector<short>> a = MemoryMarshal.Cast<short, Vector<short>>(add);
        for (int i = 0; i < dst.Length; i++)
            dst[i] = src[i] - s[i] + a[i];
    }

    static void SubSubAdd(ReadOnlySpan<short> before, Span<short> after, ReadOnlySpan<short> sub1, ReadOnlySpan<short> sub2, ReadOnlySpan<short> add)
    {
        ReadOnlySpan<Vector<short>> src = MemoryMarshal.Cast<short, Vector<short>>(before);
        Span<Vector<short>> dst = MemoryMarshal.Cast<short, Vector<short>>(after);
        ReadOnlySpan<Vector<short>> s1 = MemoryMarshal.Cast<short, Vector<short>>(sub1);
        ReadOnlySpan<Vector<short>> s2 = MemoryMarshal.Cast<short, Vector<short>>(sub2);
        ReadOnlySpan<Vector<short>> a = MemoryMarshal.Cast<short, Vector<short>>(add);
        for (int i = 0; i < dst.Length; i++)
            dst[i] = src[i] - s1[i] - s2[i] + a[i];
    }

    static void SubSubAddAdd(ReadOnlySpan<short> before, Span<short> after, ReadOnlySpan<short> sub1, ReadOnlySpan<short> sub2,
                             ReadOnlySpan<short> add1, ReadOnlySpan<short> add2)
    {
        ReadOnlySpan<Vector<short>> src = MemoryMarshal.Cast<short, Vector<short>>(before);
        Span<Vector<short>> dst = MemoryMarshal.Cast<short, Vector<short>>(after);
        ReadOnlySpan<Vector<short>> s1 = MemoryMarshal.Cast<short, Vector<short>>(sub1);
        ReadOnlySpan<Vector<short>> s2 = MemoryMarshal.Cast<short, Vector<short>>(sub2);
        ReadOnlySpan<Vector<short>> a1 = MemoryMarshal.Cast<short, Vector<short>>(add1);
        ReadOnlySpan<Vector<short>> a2 = MemoryMarshal.Cast<short, Vector<short>>(add2);
        for (int i = 0; i < dst.Length; i++)
            dst[i] = src[i] - s1[i] - s2[i] + a1[i] + a2[i];
    }
}
