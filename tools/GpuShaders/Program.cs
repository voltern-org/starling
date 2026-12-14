// SPDX-License-Identifier: Apache-2.0
using Stride.Core.IO;
using Stride.Graphics;
using Stride.Shaders;
using Stride.Shaders.Compiler;

using var provider = new FileSystemProvider("/shader", Directory.GetCurrentDirectory());
using var compiler = new EffectCompiler(provider) { UseFileSystem = true };
compiler.SourceDirectories.Add("pack");

var settings = EffectCompilerParameters.Default;
settings.Platform = GraphicsPlatform.Vulkan;
settings.Profile = GraphicsProfile.Level_11_0;
var parameters = new CompilerParameters { EffectParameters = settings };
var result = compiler.Compile(new ShaderClassSource("CompositeQuad"), parameters);
var compiled = result.Bytecode.WaitForResult();
var code = compiled.Bytecode ?? throw new InvalidOperationException(compiled.CompilationLog.ToText());

using var stream = File.Create(args[0]);
code.WriteTo(stream);
Console.WriteLine($"{args[0]}: {code.ComputeId()} ({stream.Length} bytes, {code.Stages.Length} stages)");
