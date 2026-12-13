// SPDX-License-Identifier: Apache-2.0
fn main() {
    let shader = "../draw.comp";
    println!("cargo:rerun-if-changed={shader}");
    let output = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap());
    assert!(
        std::process::Command::new("glslangValidator")
            .args(["-V", "-DVELLO", shader, "-o"])
            .arg(output.join("draw.spv"))
            .status()
            .expect("Install glslangValidator")
            .success()
    );
}
