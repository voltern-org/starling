#!/usr/bin/env bash
# Run from the repository root with the pinned .NET SDK, stable Rust and a C compiler.
set -euo pipefail

# origin/cmullins/vol-176-replace-imagesharp-rendering-with-vello-cpu
revision=a1d1fbce9d53a73de7e7f56ef339a10409a3d046
if ! git cat-file -e "$revision^{commit}" 2>/dev/null; then
    echo "Fetch the Vello CPU branch first: git fetch origin $revision" >&2
    exit 1
fi

scratch=.amp/in/orb-backup/vello
mkdir -p "$scratch"
work=$(mktemp -d "$scratch/run.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
mkdir "$work/main" "$work/vello"

inputs=(global.json .editorconfig Directory.Build.props Directory.Packages.props nuget.config
        src/Starling.{Codecs,Css,Dom,Html,Layout,Paint,RegExp,Url})
tar --exclude=bin --exclude=obj -cf - "${inputs[@]}" src/Starling.Common tools/VelloContract |
    tar -xf - -C "$work/main"
git archive "$revision" "${inputs[@]}" Directory.Build.targets | tar -xf - -C "$work/vello"
paint=src/Starling.Paint
mkdir "$work/vello/tools"
cp -R "$work/main/src/Starling.Common" "$work/vello/src/"
cp -R "$work/main/tools/VelloContract" "$work/vello/tools/"
cp "$work/main/$paint"/{RenderPlan*,RenderDevice*}.cs "$work/main/tools/VelloContract/VelloBitmapDevice.cs" "$work/vello/$paint/"
cp "$work/main/$paint/DisplayList/DisplayList.cs" "$work/vello/$paint/DisplayList/"
# Share the snapshot logic without replacing Vello's SVG paths or rasterizer.
for file in SvgNode.cs SvgImage.cs; do
    git show "8b73645074be287eefb9d1acdf3c30841bdc3e2a:$paint/Svg/$file" > "$work/base.cs"
    git merge-file "$work/vello/$paint/Svg/$file" "$work/base.cs" "$work/main/$paint/Svg/$file"
done
# Compile the shared font snapshot against the branch's own selector and face handles.
sed -i 's/public sealed class FontFaceRegistry :/public sealed partial class FontFaceRegistry :/' "$work/vello/$paint/FontFaceRegistry.cs"

# Keep Cargo's release cache across clean archives of the same revision.
mkdir -p "$scratch/target-$revision"
ln -s "$PWD/$scratch/target-$revision" "$work/vello/$paint/Native/target"

echo 'Damage submissions: Vello replays in full; main can patch an exclusive target.'
for tree in vello main; do
    echo "Testing $tree"
    project="$work/$tree/tools/VelloContract"
    dotnet build "$project" -c Debug -p:UseAppHost=false -p:SixLaborsLicenseFile="$PWD/sixlabors.lic"
    dotnet "$project/bin/Debug/net11.0/VelloContract.dll" "$work"
done
