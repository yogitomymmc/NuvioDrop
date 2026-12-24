#!/usr/bin/env python3
"""Build and verify a local Android preview with the official SDK tools."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from zipfile import ZipFile, ZIP_DEFLATED


ROOT = Path(__file__).resolve().parent
MAIN = ROOT / "app" / "src" / "main"


def run(*command):
    subprocess.run([os.fspath(arg) for arg in command], check=True)


def sdk_tool(directory, tool):
    if os.name == "nt":
        name = tool + (".bat" if tool in ("apksigner", "d8") else ".exe")
    else:
        name = tool
    result = directory / name
    if not result.is_file():
        raise SystemExit(f"SDK tool missing: {result}")
    return result


def build(args):
    android_jar = args.android_jar.resolve(strict=True)
    zxing = args.zxing.resolve(strict=True)
    tools = args.build_tools.resolve(strict=True)
    output = args.output.resolve()
    key = args.keystore.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    key.parent.mkdir(parents=True, exist_ok=True)
    aapt = sdk_tool(tools, "aapt2")
    d8 = sdk_tool(tools, "d8")
    align = sdk_tool(tools, "zipalign")
    signer = sdk_tool(tools, "apksigner")
    with tempfile.TemporaryDirectory(prefix="nuvio-android-", dir=output.parent) as temp:
        scratch = Path(temp)
        assets = scratch / "assets"
        dex = scratch / "dex"
        classes = scratch / "classes"
        for folder in (assets, dex, classes):
            folder.mkdir()
        for asset, shared in (("tiles.png", "TransferIcons.png"),
                              ("laptop.png", "Laptop.png"), ("nearby.png", "Nearby.png")):
            file = MAIN / "assets" / asset
            if not file.is_file():
                file = ROOT.parent / "ios" / "NuvioDrop" / shared
            shutil.copyfile(file, assets / asset)
        shutil.copyfile(ROOT / "licenses" / "ZXing-LICENSE.txt", assets / "ZXing-LICENSE.txt")
        shutil.copyfile(ROOT / "licenses" / "Inter-OFL.txt", assets / "Inter-OFL.txt")
        # Preserve the dependency's notices alongside the packaged resource.
        with ZipFile(zxing) as library:
            for entry in library.namelist():
                filename = entry.rsplit("/", 1)[-1]
                if entry.startswith("META-INF/") and filename.upper().startswith(("LICENSE", "NOTICE")):
                    (assets / ("ZXing-" + filename)).write_bytes(library.read(entry))

        resources = scratch / "resources.zip"
        unsigned = scratch / "unsigned.apk"
        aligned = scratch / "aligned.apk"
        java_resources = scratch / "java-resources"
        java_resources.mkdir()
        run(aapt, "compile", "--dir", MAIN / "res", "-o", resources)
        run(aapt, "link", "-I", android_jar, "--manifest", MAIN / "AndroidManifest.xml",
            "-A", assets, "--java", java_resources, "-o", unsigned, resources)
        lambda_stubs = tools / "core-lambda-stubs.jar"
        if not lambda_stubs.is_file():
            raise SystemExit(f"SDK lambda stubs missing: {lambda_stubs}")
        boot = os.pathsep.join(map(os.fspath, (lambda_stubs, android_jar)))
        run("javac", "-encoding", "UTF-8", "-source", "8", "-target", "8", "-bootclasspath",
            boot, "-cp", zxing, "-d", classes, *sorted((MAIN / "java").rglob("*.java")),
            *sorted(java_resources.rglob("*.java")))
        run(d8, "--release", "--lib", android_jar, "--min-api", "26", "--output", dex,
            *sorted(classes.rglob("*.class")), zxing)
        with ZipFile(unsigned, "a", compression=ZIP_DEFLATED) as apk:
            for file in sorted(dex.glob("classes*.dex")):
                apk.write(file, file.name)
        run(align, "-f", "4", unsigned, aligned)
        if not key.exists():
            run("keytool", "-genkeypair", "-keystore", key, "-storetype", "PKCS12",
                "-storepass", "android", "-keypass", "android", "-alias", "preview", "-keyalg", "RSA",
                "-keysize", "2048", "-validity", "10000", "-dname", "CN=NuvioDrop Local Preview")

        signed = scratch / "signed.apk"
        run(signer, "sign", "--ks", key, "--ks-pass", "pass:android", "--ks-key-alias", "preview",
            "--out", signed, aligned)
        run(signer, "verify", "--verbose", signed)
        run(align, "-c", "4", signed)
        with ZipFile(signed) as apk:
            assert apk.testzip() is None
            assert {"AndroidManifest.xml", "assets/tiles.png", "assets/laptop.png",
                    "assets/nearby.png", "classes.dex"} <= set(apk.namelist())
        signed.replace(output)
    print(output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--android-jar", type=Path, required=True)
    parser.add_argument("--build-tools", type=Path, required=True)
    parser.add_argument("--zxing", type=Path, required=True, help="Local ZXing core 3.5.3 JAR")
    parser.add_argument("--keystore", type=Path, required=True, help="Private preview key outside the source tree")
    parser.add_argument("--output", type=Path, required=True)
    build(parser.parse_args())
