//! DeskMouse 统一原生二进制入口（守护引擎 + Agent CLI）。

fn main() {
    let code = desk_daemon::cli::run_process();
    std::process::exit(code);
}
