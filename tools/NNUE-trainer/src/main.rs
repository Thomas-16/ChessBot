//! NNUE trainer for ChessBot, built on bullet (https://github.com/jw1912/bullet).
//!
//! Network: (768 -> 256)x2 -> 1 with SCReLU, quantised to i16 (QA = 255, QB = 64).
//! Data:    the first 1 GB of Stockfish's nodes5000pv2_UHO.binpack, downloaded by
//!          tools/NNUE-training-data-gen/fetch_binpack.py.
//!
//! Needs the CUDA Toolkit, with the CUDA_PATH environment variable set (its installer does this).
//!
//! Usage, from this folder:
//!     cargo run -r -- stats    count the positions the filter keeps and fit EVAL_SCALE to the game results
//!     cargo run -r             train; checkpoints go to ./checkpoints/<NET_ID>-<superbatch>/quantised.bin

use std::{fs::File, path::Path, process, time::Instant};

use bullet::{
    game::inputs::Chess768,
    nn::optimiser::AdamW,
    trainer::{
        save::SavedFormat,
        schedule::{TrainingSchedule, TrainingSteps, lr, wdl},
        settings::LocalSettings,
    },
    value::{
        ValueTrainerBuilder,
        loader::sfbinpack::{MoveType, PieceType, SfBinpackLoader, TrainingDataEntry},
    },
};
use sfbinpack::CompressedTrainingDataEntryReader;

const DATA_PATH: &str =
    concat!(env!("CARGO_MANIFEST_DIR"), "/../NNUE-training-data-gen/data/nodes5000pv2_UHO_1024MB.binpack");
const OUTPUT_DIR: &str = concat!(env!("CARGO_MANIFEST_DIR"), "/checkpoints");

// Network
const NET_ID: &str = "chessbot-768x256";
const HIDDEN_SIZE: usize = 256;
const QA: i16 = 255;
const QB: i16 = 64;

// Training targets.
// Binpack scores are in Stockfish's internal units, not centipawns, and the score part of the
// target is sigmoid(score / EVAL_SCALE). 278 is the value `stats` fitted to the game results of
// nodes5000pv2_UHO_1024MB.binpack (MSE 0.0357, against 0.0382 for bullet's default of 400).
// The net's raw output is therefore in units of score / 278; the engine scales it when it loads the net.
const EVAL_SCALE: f32 = 278.0;
// Share of the target taken from the game result instead of the score. Stockfish's score at
// 5000 nodes is the stronger signal; results add a little long-term information.
const WDL_PROPORTION: f32 = 0.3;

// Schedule: 1 superbatch = 6104 batches of 16384 = ~100M positions
const BATCH_SIZE: usize = 16_384;
const BATCHES_PER_SUPERBATCH: usize = 6104;
const SUPERBATCHES: usize = 40;
const SAVE_RATE: usize = 10;
const INITIAL_LR: f32 = 0.001;

// Filter (same rules as main.py: the engine's eval only runs on quiet positions)
const MIN_PLY: u16 = 16;
const MAX_ABS_SCORE: u16 = 6000; // internal units, roughly 20-30 pawns depending on the Stockfish version

// Data loading
const BINPACK_THREADS: usize = 8; // decode and filter the binpack
const BATCH_THREADS: usize = 4; // turn positions into training batches
const SHUFFLE_BUFFER_MB: usize = 1024; // binpacks are in game order, so positions are shuffled in this buffer

fn main() {
    if !Path::new(DATA_PATH).is_file() {
        eprintln!("Training data not found: {DATA_PATH}");
        eprintln!("Download it with tools/NNUE-training-data-gen/fetch_binpack.py");
        process::exit(1);
    }

    match std::env::args().nth(1).as_deref() {
        None | Some("train") => train(),
        Some("stats") => stats(),
        Some(other) => {
            eprintln!("Unknown command '{other}'. Use `train` (the default) or `stats`.");
            process::exit(2);
        }
    }
}

// ============================== filter ==============================

#[derive(Clone, Copy)]
enum Reject {
    EarlyPly,
    InCheck,
    SpecialMove,
    Capture,
    ExtremeScore,
}

impl Reject {
    const ALL: [Reject; 5] = [Reject::EarlyPly, Reject::InCheck, Reject::SpecialMove, Reject::Capture, Reject::ExtremeScore];

    fn describe(self) -> String {
        match self {
            Reject::EarlyPly => format!("ply below {MIN_PLY}"),
            Reject::InCheck => "side to move in check".to_string(),
            Reject::SpecialMove => "best move is a promotion, castling or en passant".to_string(),
            Reject::Capture => "best move is a capture".to_string(),
            Reject::ExtremeScore => format!("|score| above {MAX_ABS_SCORE}"),
        }
    }
}

fn reject_reason(entry: &TrainingDataEntry) -> Option<Reject> {
    if entry.ply < MIN_PLY {
        Some(Reject::EarlyPly)
    } else if entry.pos.is_checked(entry.pos.side_to_move()) {
        Some(Reject::InCheck)
    } else if entry.mv.mtype() != MoveType::Normal {
        Some(Reject::SpecialMove)
    } else if entry.pos.piece_at(entry.mv.to()).piece_type() != PieceType::None {
        Some(Reject::Capture)
    } else if entry.score.unsigned_abs() > MAX_ABS_SCORE {
        Some(Reject::ExtremeScore)
    } else {
        None
    }
}

fn keep(entry: &TrainingDataEntry) -> bool {
    reject_reason(entry).is_none()
}

// ============================== train ==============================

fn train() {
    let mut trainer = ValueTrainerBuilder::default()
        .dual_perspective()
        // the default AdamW params clip weights to [-1.98, 1.98], which keeps quantisation safe
        .optimiser(AdamW)
        .inputs(Chess768)
        // read by the engine: l0w, l0b, l1w, l1b, little-endian i16, padded to a multiple of 64 bytes
        .save_format(&[
            SavedFormat::id("l0w").round().quantise::<i16>(QA),
            SavedFormat::id("l0b").round().quantise::<i16>(QA),
            SavedFormat::id("l1w").round().quantise::<i16>(QB),
            SavedFormat::id("l1b").round().quantise::<i16>(QA * QB),
        ])
        // target = WDL_PROPORTION * result + (1 - WDL_PROPORTION) * sigmoid(score / EVAL_SCALE)
        .loss_fn(|output, target| output.sigmoid().squared_error(target))
        .build(|builder, stm_inputs, ntm_inputs| {
            let l0 = builder.new_affine("l0", 768, HIDDEN_SIZE);
            let l1 = builder.new_affine("l1", 2 * HIDDEN_SIZE, 1);

            let stm_hidden = l0.forward(stm_inputs).screlu();
            let ntm_hidden = l0.forward(ntm_inputs).screlu();
            l1.forward(stm_hidden.concat(ntm_hidden))
        });

    let schedule = TrainingSchedule {
        net_id: NET_ID.to_string(),
        eval_scale: EVAL_SCALE,
        steps: TrainingSteps {
            batch_size: BATCH_SIZE,
            batches_per_superbatch: BATCHES_PER_SUPERBATCH,
            start_superbatch: 1,
            end_superbatch: SUPERBATCHES,
        },
        wdl_scheduler: wdl::ConstantWDL { value: WDL_PROPORTION },
        lr_scheduler: lr::CosineDecayLR {
            initial_lr: INITIAL_LR,
            final_lr: INITIAL_LR * 0.3f32.powi(5),
            final_superbatch: SUPERBATCHES,
        },
        save_rate: SAVE_RATE,
    };

    let settings =
        LocalSettings { threads: BATCH_THREADS, test_set: None, output_directory: OUTPUT_DIR, batch_queue_size: 64 };

    let data_loader = SfBinpackLoader::new(DATA_PATH, SHUFFLE_BUFFER_MB, BINPACK_THREADS, keep);

    trainer.run(&schedule, &settings, &data_loader);
}

// ============================== stats ==============================

/// Game results of the kept positions that share one score (side to move's point of view)
#[derive(Clone, Copy, Default)]
struct ScoreBin {
    n: u64,
    results: f64,
    results_sq: f64,
}

fn stats() {
    let file = File::open(DATA_PATH).expect("cannot open the binpack");
    let file_size = file.metadata().map(|m| m.len()).unwrap_or(1).max(1);
    let mut reader = CompressedTrainingDataEntryReader::new(file).expect("not a valid binpack");

    let offset = i32::from(MAX_ABS_SCORE);
    let mut bins = vec![ScoreBin::default(); 2 * usize::from(MAX_ABS_SCORE) + 1];
    let mut rejected = [0u64; Reject::ALL.len()];
    let mut outcomes = [0u64; 3]; // loss, draw, win for the side to move
    let mut total: u64 = 0;
    let start = Instant::now();

    println!("Reading {DATA_PATH}");
    while reader.has_next() {
        let entry = reader.next();
        total += 1;

        match reject_reason(&entry) {
            Some(reason) => rejected[reason as usize] += 1,
            None => {
                let outcome = entry.result.clamp(-1, 1);
                let r = f64::from(outcome + 1) / 2.0;
                let bin = &mut bins[(i32::from(entry.score) + offset) as usize];
                bin.n += 1;
                bin.results += r;
                bin.results_sq += r * r;
                outcomes[(outcome + 1) as usize] += 1;
            }
        }

        if total % 50_000_000 == 0 {
            println!("  {:>15} positions ({:.0}%)", thousands(total), 100.0 * reader.read_bytes() as f64 / file_size as f64);
        }
    }

    let kept: u64 = outcomes.iter().sum();
    let pct = |n: u64| 100.0 * n as f64 / total.max(1) as f64;
    let file_mb = file_size as f64 / (1024.0 * 1024.0);

    println!();
    println!("{} positions in {file_mb:.0} MB, read in {:.0}s", thousands(total), start.elapsed().as_secs_f64());
    println!("Dropped:");
    for reason in Reject::ALL {
        let n = rejected[reason as usize];
        println!("  {:>15}  {:>5.1}%  {}", thousands(n), pct(n), reason.describe());
    }
    println!("Kept:");
    println!("  {:>15}  {:>5.1}%  (~{} per MB of binpack)", thousands(kept), pct(kept), thousands((kept as f64 / file_mb) as u64));

    if kept == 0 {
        return;
    }

    let share = |n: u64| 100.0 * n as f64 / kept as f64;
    println!(
        "Results of kept positions, side to move: win {:.1}%, draw {:.1}%, loss {:.1}%",
        share(outcomes[2]),
        share(outcomes[1]),
        share(outcomes[0])
    );

    // Same idea as Texel tuning: the scale at which sigmoid(score / scale) best predicts the result
    let (best_scale, best_mse) = (50..=3000)
        .map(|s| (s, score_result_mse(&bins, offset, f64::from(s))))
        .min_by(|a, b| a.1.total_cmp(&b.1))
        .unwrap();
    let current_mse = score_result_mse(&bins, offset, f64::from(EVAL_SCALE));

    println!();
    println!("Eval scale that best fits the game results: {best_scale} (MSE {best_mse:.5})");
    println!("EVAL_SCALE in main.rs is {EVAL_SCALE} (MSE {current_mse:.5})");
}

/// Mean squared error between sigmoid(score / scale) and the game result over all kept positions
fn score_result_mse(bins: &[ScoreBin], offset: i32, scale: f64) -> f64 {
    let mut sum = 0.0;
    let mut n = 0u64;
    for (i, bin) in bins.iter().enumerate().filter(|(_, b)| b.n > 0) {
        let score = (i as i32 - offset) as f64;
        let p = 1.0 / (1.0 + (-score / scale).exp());
        // sum over positions of (p - r)^2 = n p^2 - 2 p sum(r) + sum(r^2)
        sum += bin.n as f64 * p * p - 2.0 * p * bin.results + bin.results_sq;
        n += bin.n;
    }
    sum / n.max(1) as f64
}

fn thousands(n: u64) -> String {
    let digits = n.to_string();
    let mut out = String::with_capacity(digits.len() + digits.len() / 3);
    for (i, c) in digits.chars().enumerate() {
        if i > 0 && (digits.len() - i) % 3 == 0 {
            out.push(',');
        }
        out.push(c);
    }
    out
}
