// SPDX-License-Identifier: Apache-2.0
use std::{env, path::PathBuf};

fn main() {
    println!("cargo:rerun-if-env-changed=STARLING_LIB_DIR");
    let ios = env::var("CARGO_CFG_TARGET_OS").unwrap() == "ios";
    let dir = env::var_os("STARLING_LIB_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            assert!(!ios, "Use ios/build.py to build the iOS app");
            PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../artifacts/rune-host/lib")
        });
    let library = if ios {
        "StarlingNative.framework/StarlingNative"
    } else {
        "libStarling.Native.dylib"
    };
    let file = dir.join(library);
    println!("cargo:rerun-if-changed={}", file.display());
    assert!(
        file.is_file(),
        "Missing {}. See README.md for build steps.",
        file.display()
    );
    let dir = dir.canonicalize().unwrap();
    if ios {
        println!("cargo:rustc-link-search=framework={}", dir.display());
        println!("cargo:rustc-link-lib=framework=StarlingNative");
        println!("cargo:rustc-link-arg=-Wl,-rpath,@executable_path/Frameworks");
    } else {
        println!("cargo:rustc-link-search=native={}", dir.display());
        println!("cargo:rustc-link-lib=dylib=Starling.Native");
        println!("cargo:rustc-link-arg=-Wl,-rpath,{}", dir.display());
    }
}
