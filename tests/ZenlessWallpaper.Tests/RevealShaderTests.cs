using Vortice.D3DCompiler;
using Vortice.Direct3D11.Shader;
using ZenlessWallpaper.Graphics;
using ZenlessWallpaper.Rendering;

namespace ZenlessWallpaper.Tests;

public sealed class RevealShaderTests
{
    [Theory]
    [InlineData("VSMain", "vs_5_0")]
    [InlineData("PS", "ps_5_0")]
    public void RevealShader_CompilesWithZeroErrors(
        string entryPoint,
        string profile)
    {
        var result = Compiler.Compile(
            RevealShader.Source,
            entryPoint,
            "RevealShader.hlsl",
            profile,
            out var code,
            out var errors);

        using (code)
        using (errors)
        {
            var diagnostics = errors?.AsString() ?? string.Empty;
            Assert.True(result.Success, $"Shader compile failed for {entryPoint}/{profile}: {diagnostics}");
            Assert.DoesNotContain("error ", diagnostics, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(code);
            Assert.True((ulong)code!.BufferSize > 0);
        }

        var bytecode = Compiler.Compile(
            RevealShader.Source,
            entryPoint,
            "RevealShader.hlsl",
            profile);
        Assert.False(bytecode.IsEmpty);
    }

    [Fact]
    public void RevealShader_AndConstantBufferContract_MatchUpdatedLayerLayout()
    {
        Assert.Equal(88, DCompRevealOverlay.ConstantFloatCount);
        Assert.Equal(352, DCompRevealOverlay.ConstantBufferBytes);
        Assert.Equal(0, DCompRevealOverlay.ConstantBufferBytes % 16);
        Assert.Equal(
            DCompRevealOverlay.ConstantFloatCount * sizeof(float),
            DCompRevealOverlay.ConstantBufferBytes);

        Assert.Contains("register(t8)", RevealShader.Source, StringComparison.Ordinal);
        Assert.Contains("float4 layerParams;", RevealShader.Source, StringComparison.Ordinal);
        Assert.Contains("float4 layerAvail;", RevealShader.Source, StringComparison.Ordinal);
        Assert.Contains("SampleCover(", RevealShader.Source, StringComparison.Ordinal);
        Assert.Contains("EvalLayerBg(", RevealShader.Source, StringComparison.Ordinal);

        var psBytecode = Compiler.Compile(
            RevealShader.Source,
            "PS",
            "RevealShader.hlsl",
            "ps_5_0");
        Assert.False(psBytecode.IsEmpty);

        using var reflection = Compiler.Reflect<ID3D11ShaderReflection>(psBytecode.Span);
        using var paramsBuffer = reflection.GetConstantBufferByName("Params");
        Assert.Equal("Params", paramsBuffer.Description.Name);
        Assert.Equal((uint)DCompRevealOverlay.ConstantBufferBytes, paramsBuffer.Description.Size);
    }
}
