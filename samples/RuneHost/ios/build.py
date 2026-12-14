#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
"""Build RuneHost.app for an Apple silicon simulator or a physical iOS device."""

import argparse
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess


HOST = Path(__file__).resolve().parents[1]
ROOT = HOST.parents[1]
MIN_IOS = "15.0"


def build_framework(out, rid):
    framework = out / "StarlingNative.framework"
    framework.mkdir(parents=True, exist_ok=True)
    subprocess.run([
        "dotnet", "publish", ROOT / "src/Starling.Native", "-c", "Release", "-r", rid,
        "--artifacts-path", out / "dotnet", "-o", out / "native",
        "-p:PublishAotUsingRuntimePack=true", f"-p:AppleMinOSVersion={MIN_IOS}",
        "-p:SharedLibraryInstallName=@rpath/StarlingNative.framework/StarlingNative",
    ], cwd=ROOT, check=True)
    # Cargo watches this binary. Preserve its timestamp when the publish is up to date.
    shutil.copy2(out / "native/libStarling.Native.dylib", framework / "StarlingNative")
    (framework / "StarlingNative").chmod(0o755)
    (framework / "Info.plist").write_bytes(plistlib.dumps({
        "CFBundleExecutable": "StarlingNative",
        "CFBundleIdentifier": "dev.starling.StarlingNative",
        "CFBundleName": "StarlingNative",
        "CFBundlePackageType": "FMWK",
        "CFBundleShortVersionString": "0.1.0",
        "CFBundleVersion": "1",
        "MinimumOSVersion": MIN_IOS,
    }))
    return framework


def build_host(out, target, args):
    env = dict(os.environ, STARLING_LIB_DIR=str(out), IPHONEOS_DEPLOYMENT_TARGET=MIN_IOS)
    profile = "debug" if args.target == "sim" else "release"
    flags = ["--release"] if profile == "release" else []
    subprocess.run(["cargo", "build", "--locked", "--target", target, *flags],
                   cwd=HOST, env=env, check=True)
    # Use the bundler from the same Rune revision that Cargo compiled.
    metadata = json.loads(subprocess.check_output([
        "cargo", "metadata", "--locked", "--format-version", "1", "--filter-platform", target,
    ], cwd=HOST, env=env))
    manifest = next(Path(p["manifest_path"]) for p in metadata["packages"] if p["name"] == "rune")
    binary = Path(metadata["target_directory"]) / target / profile / "rune-host"
    subprocess.run([
        manifest.parents[2] / "scripts/ios-app", HOST, "--binary", binary,
        "--target", args.target, "--name", "RuneHost", "--display-name", "Starling",
        "--bundle-id", args.bundle_id, "--deployment-target", MIN_IOS, "--out", out, "--no-sign",
    ], check=True)
    return out / "RuneHost.app"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("target", choices=["sim", "device"])
    parser.add_argument("--bundle-id", default="dev.starling.RuneHost")
    parser.add_argument("--sign", help="Apple Development signing identity")
    parser.add_argument("--provisioning-profile", type=Path)
    parser.add_argument("--entitlements", type=Path)
    args = parser.parse_args()
    signing = [args.sign, args.provisioning_profile, args.entitlements]
    if any(signing) and (args.target != "device" or not all(signing)):
        parser.error("Use --sign, --provisioning-profile and --entitlements together with device.")
    for path in (args.provisioning_profile, args.entitlements):
        if path and not path.is_file():
            parser.error(f"File not found: {path}")

    simulator = args.target == "sim"
    out = ROOT / "artifacts/rune-ios" / args.target
    framework = build_framework(out, "iossimulator-arm64" if simulator else "ios-arm64")
    app = build_host(out, "aarch64-apple-ios-sim" if simulator else "aarch64-apple-ios", args)
    embedded = app / "Frameworks" / framework.name
    shutil.copytree(framework, embedded)
    if simulator or args.sign:
        sign = ["codesign", "--force", "--sign", "-" if simulator else args.sign]
        subprocess.run([*sign, embedded], check=True)
        if not simulator:
            shutil.copy(args.provisioning_profile, app / "embedded.mobileprovision")
            sign.extend(["--entitlements", args.entitlements])
        subprocess.run([*sign, app], check=True)
        subprocess.run(["codesign", "--verify", "--deep", "--strict", app], check=True)
    print(app)


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        raise SystemExit(error.returncode) from None
