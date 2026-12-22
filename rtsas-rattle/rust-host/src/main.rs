#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use eframe::egui;
use std::path::PathBuf;

mod app;
mod config;
mod demo;
mod model;
mod monitor;
mod rattle;
mod remote_api;
mod security;
mod storage;
mod streaming;
mod ui;

fn main() -> eframe::Result {
    let args: Vec<String> = std::env::args().collect();
    let mut data_dir: Option<PathBuf> = None;
    for index in 1..args.len() {
        if args[index].eq_ignore_ascii_case("--data-dir") && index + 1 < args.len() {
            data_dir = Some(PathBuf::from(&args[index + 1]));
            break;
        }
    }

    if args.iter().any(|a| a.eq_ignore_ascii_case("--check-rattle")) {
        let rattle = rattle::RattleDecisions::new(rattle::RATTLE_WASM);
        println!(
            "core_in_use={} version={} error={} fallback={}",
            rattle.core_in_use(),
            rattle.core_version(),
            rattle.core_error(),
            rattle.fallback_count()
        );
        return Ok(());
    }

    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_inner_size([1280.0, 800.0])
            .with_min_inner_size([1000.0, 680.0])
            .with_maximized(true)
            .with_title("RTSAS Rattle Rust Host"),
        ..Default::default()
    };
    eframe::run_native(
        "RTSAS Rattle Rust Host",
        options,
        Box::new(move |cc| Ok(Box::new(ui::RustHostApp::new(cc, data_dir.clone())))),
    )
}
