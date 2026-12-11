"""
NNUE training data generator.

Stockfish plays itself from randomised openings at a fixed node count. Every quiet
position where Stockfish moves is recorded with its search score and, once the game
ends, the game result.

Usage:
    python main.py            generate data (Ctrl+C to stop; restarting appends)

Each worker writes ./data/bullet_<id>.txt in bullet's text format, flushed after every
finished game, ready for bullet-utils:
    <FEN> | <score cp> | <result>

Score and result are from WHITE's point of view, as bullet expects (result 1.0 / 0.5 / 0.0).
Positions in check, positions where the best move is a capture or promotion, and
|score| above MAX_ABS_SCORE (which includes mate scores) are not written.
"""

import multiprocessing as mp
import random
import sys
import time
from pathlib import Path

import chess
import chess.engine

STOCKFISH_PATH = r"S:\Chess Engines\stockfish-windows-x86-64-universal\stockfish\stockfish-windows-x86-64-universal.exe"
OUT_DIR = Path(__file__).resolve().parent / "data"

NUM_WORKERS = 16
TOTAL_GAMES = 1_000_000  # ~1M games for ~100M positions total
GAMES_PER_WORKER = TOTAL_GAMES // NUM_WORKERS

# Stockfish search settings
NODES_PER_MOVE = 5000
HASH_MB = 16

# Opening randomisation
RANDOM_PLIES = (8, 9)          # 8 or 9 so either side can be to move when real play starts
MAX_OPENING_IMBALANCE = 1000   # cp; discard the game if the opening is already this lopsided

# Adjudication (scores in Stockfish's centipawns, White's point of view)
MATE_SCORE = 32000
WIN_ADJ_SCORE = 2500           # +-25 pawns...
WIN_ADJ_PLIES = 4              # ...for this many plies in a row -> win for that side
DRAW_ADJ_MIN_PLY = 80          # draw adjudication only after this ply
DRAW_ADJ_SCORE = 10            # |score| <= 0.10 pawns...
DRAW_ADJ_PLIES = 12            # ...for this many plies in a row -> draw
MAX_PLIES = 400                # games longer than this are scored as draws

# Filter (the engine's eval only runs on quiet positions)
MAX_ABS_SCORE = 3000           # drop |score| above 30 pawns, which also drops mate scores

REPORT_INTERVAL_SEC = 30


def keep_position(score: int, in_check: bool, noisy: bool) -> bool:
    """No positions in check, no captures/promotions as best move, no mates."""
    return not in_check and not noisy and abs(score) <= MAX_ABS_SCORE


def play_one_game(engine: chess.engine.SimpleEngine):
    """
    Plays one game. Returns (records, result) or None if the game was discarded.
    records: list of (fen, white score) for the positions that pass the filter
    result:  "1.0" / "0.5" / "0.0" from White's point of view
    """
    board = chess.Board()

    # Before starting, play 8-9 random legal moves from the opening position
    for _ in range(random.choice(RANDOM_PLIES)):
        moves = list(board.legal_moves)
        if not moves:
            return None
        board.push(random.choice(moves))

    game_token = object()  # a new object per game makes python-chess send "ucinewgame"
    limit = chess.engine.Limit(nodes=NODES_PER_MOVE)

    records = []
    result = None
    first_search = True
    win_streak = 0    # >0: consecutive plies White is winning, <0: same for Black
    draw_streak = 0

    while result is None:
        # Checkmate, stalemate, insufficient material (outcome), then threefold / 50-move.
        # Cheaper than outcome(claim_draw=True), which also tries every legal move for repetitions.
        outcome = board.outcome()
        if outcome is not None:
            result = {True: "1.0", False: "0.0", None: "0.5"}[outcome.winner]
            break
        if board.is_repetition(3) or board.halfmove_clock >= 100 or board.ply() >= MAX_PLIES:
            result = "0.5"
            break

        play = engine.play(board, limit, info=chess.engine.INFO_SCORE, game=game_token)
        move = play.move
        pov_score = play.info.get("score")
        if move is None or pov_score is None:
            return None

        score = pov_score.white().score(mate_score=MATE_SCORE)

        # Balance check on the first searched position
        if first_search:
            if abs(score) > MAX_OPENING_IMBALANCE:
                return None
            first_search = False

        noisy = board.is_capture(move) or move.promotion is not None
        if keep_position(score, board.is_check(), noisy):
            records.append((board.fen(), score))
        board.push(move)

        # Win adjudication: one side clearly winning for several plies in a row
        if score >= WIN_ADJ_SCORE:
            win_streak = win_streak + 1 if win_streak > 0 else 1
        elif score <= -WIN_ADJ_SCORE:
            win_streak = win_streak - 1 if win_streak < 0 else -1
        else:
            win_streak = 0

        if win_streak >= WIN_ADJ_PLIES:
            result = "1.0"
        elif win_streak <= -WIN_ADJ_PLIES:
            result = "0.0"

        # Draw adjudication: dead-level score for a long stretch late in the game
        if board.ply() >= DRAW_ADJ_MIN_PLY and abs(score) <= DRAW_ADJ_SCORE:
            draw_streak += 1
        else:
            draw_streak = 0

        if result is None and draw_streak >= DRAW_ADJ_PLIES:
            result = "0.5"

    if not records:
        return None
    return records, result


def worker(worker_id: int, n_games: int, games_done, positions_done):
    # Fresh OS entropy per process and per run, so workers (and restarts) never replay the same openings
    random.seed()
    out_path = OUT_DIR / f"bullet_{worker_id}.txt"

    try:
        # setpgrp: Stockfish runs in its own process group, so Ctrl+C stops this worker
        # cleanly instead of killing the engine mid-search
        with chess.engine.SimpleEngine.popen_uci(STOCKFISH_PATH, setpgrp=True) as engine, \
                open(out_path, "a", encoding="utf-8", newline="\n") as f:
            engine.configure({"Threads": 1, "Hash": HASH_MB})

            finished = 0
            while finished < n_games:
                game = play_one_game(engine)
                if game is None:
                    continue  # discarded game: doesn't count towards the target
                records, result = game

                f.write("".join(f"{fen} | {score} | {result}\n" for fen, score in records))
                f.flush()
                finished += 1

                with games_done.get_lock():
                    games_done.value += 1
                with positions_done.get_lock():
                    positions_done.value += len(records)
    except KeyboardInterrupt:
        pass


def format_duration(seconds: float) -> str:
    seconds = int(seconds)
    return f"{seconds // 3600}h{(seconds % 3600) // 60:02d}m{seconds % 60:02d}s"


def report(start_time: float, games: int, positions: int, procs: list[mp.Process]):
    elapsed = max(time.time() - start_time, 1e-9)
    alive = sum(p.is_alive() for p in procs)
    data_mb = sum(f.stat().st_size for f in OUT_DIR.glob("bullet_*.txt")) / (1024 * 1024)

    games_per_sec = games / elapsed
    eta = format_duration((TOTAL_GAMES - games) / games_per_sec) if games_per_sec > 0 else "?"

    print(f"[{format_duration(elapsed)}] games {games:,}/{TOTAL_GAMES:,} | "
          f"positions {positions:,} ({positions / elapsed:,.0f}/s) | "
          f"workers {alive}/{len(procs)} | data {data_mb:,.0f} MB | ETA {eta}",
          flush=True)


def generate():
    if not Path(STOCKFISH_PATH).is_file():
        sys.exit(f"Stockfish not found at: {STOCKFISH_PATH}")
    OUT_DIR.mkdir(parents=True, exist_ok=True)

    games_done = mp.Value("q", 0)
    positions_done = mp.Value("q", 0)

    print(f"{NUM_WORKERS} workers, {GAMES_PER_WORKER:,} games each, {NODES_PER_MOVE} nodes/move")
    print(f"Writing to {OUT_DIR}  (Ctrl+C to stop; finished games are kept)")

    procs = [mp.Process(target=worker, args=(i, GAMES_PER_WORKER, games_done, positions_done))
             for i in range(NUM_WORKERS)]
    for p in procs:
        p.start()

    start_time = time.time()
    next_report = start_time + REPORT_INTERVAL_SEC
    try:
        while any(p.is_alive() for p in procs):
            time.sleep(1)
            if time.time() >= next_report:
                report(start_time, games_done.value, positions_done.value, procs)
                next_report += REPORT_INTERVAL_SEC
    except KeyboardInterrupt:
        print("\nStopping workers...")

    for p in procs:
        p.join(timeout=30)
        if p.is_alive():
            p.terminate()

    print("Done.")
    report(start_time, games_done.value, positions_done.value, procs)


if __name__ == "__main__":
    generate()
