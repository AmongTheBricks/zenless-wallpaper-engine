using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using ZenlessWallpaper.Graphics;
using ZenlessWallpaper.Interop;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Stage-1 GPU validation. Creates a D3D11 hardware device, compiles the
/// intended full-screen shader, and creates a DirectComposition device. No
/// window, swap chain or visible surface is created.
/// </summary>
internal static class GpuProbeService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Run()
    {
        var report = new StringBuilder();
        report.AppendLine("Zenless Wallpaper - GPU probe (stage 1)");
        report.AppendLine("======================================");
        report.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        report.AppendLine($"Process: {Environment.ProcessPath ?? "(unknown)"}");
        report.AppendLine($"PID: {Environment.ProcessId}; session: {TryGetSessionId()}");
        report.AppendLine($"OS: {Environment.OSVersion.VersionString} (build {Environment.OSVersion.Version.Build})");
        report.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}; CLR {Environment.Version}");
        report.AppendLine($"Architecture: {RuntimeInformation.ProcessArchitecture}");
        report.AppendLine($"Vortice.Direct3D11: {GetAssemblyVersion(typeof(D3D11))}");
        report.AppendLine($"Vortice.DXGI: {GetAssemblyVersion(typeof(DXGI))}");
        report.AppendLine($"Vortice.D3DCompiler: {GetAssemblyVersion(typeof(Compiler))}");
        report.AppendLine($"Vortice.DirectComposition: {GetAssemblyVersion(typeof(DComp))}");
        report.AppendLine();

        var d3dOk = false;
        var shaderOk = false;
        var dcompOk = false;

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDCompositionDevice? dcompDevice = null;

        try
        {
            report.AppendLine("[D3D11]");
            var featureLevels = new[]
            {
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
            };

            var d3dResult = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                featureLevels,
                out device,
                out var featureLevel,
                out context);

            if (d3dResult.Failure)
            {
                report.AppendLine(
                    $"Initial creation with 11_1/11_0 failed: HRESULT=0x{d3dResult.Code:X8} " +
                    $"({d3dResult.Description})");
                report.AppendLine("Retrying with feature level 11_0 only...");

                device?.Dispose();
                context?.Dispose();
                device = null;
                context = null;

                d3dResult = D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    new[] { FeatureLevel.Level_11_0 },
                    out device,
                    out featureLevel,
                    out context);
            }

            if (d3dResult.Success && device is not null && context is not null)
            {
                d3dOk = true;
                report.AppendLine("Device creation: SUCCESS");
                report.AppendLine($"Feature level: {featureLevel}");
                report.AppendLine($"BGRA support requested: {DeviceCreationFlags.BgraSupport}");
                report.AppendLine($"Device pointer: 0x{device.NativePointer.ToInt64():X}");

                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                var description = adapter.Description;
                report.AppendLine($"Adapter: {description.Description}");
                report.AppendLine(
                    $"VendorId=0x{description.VendorId:X4}, DeviceId=0x{description.DeviceId:X4}, " +
                    $"SubSysId=0x{description.SubsystemId:X8}, Revision={description.Revision}");
                report.AppendLine(
                    $"DedicatedVideoMemory={(ulong)description.DedicatedVideoMemory} bytes, " +
                    $"SharedSystemMemory={(ulong)description.SharedSystemMemory} bytes");

                report.AppendLine();
                report.AppendLine("[DirectComposition]");
                var dcompResult = DComp.DCompositionCreateDevice(
                    dxgiDevice,
                    out dcompDevice);

                if (dcompResult.Success && dcompDevice is not null)
                {
                    dcompOk = true;
                    report.AppendLine("Device creation: SUCCESS");
                    report.AppendLine(
                        $"IDCompositionDevice pointer: 0x{dcompDevice.NativePointer.ToInt64():X}");
                }
                else
                {
                    report.AppendLine(
                        $"Device creation: FAILED HRESULT=0x{dcompResult.Code:X8} " +
                        $"({dcompResult.Description})");
                }
            }
            else
            {
                report.AppendLine("Device creation: FAILED");
                report.AppendLine(
                    $"HRESULT=0x{d3dResult.Code:X8} ({d3dResult.Description})");
            }
        }
        catch (Exception exception)
        {
            report.AppendLine($"[D3D11] EXCEPTION: {exception.GetType().Name}: {exception.Message}");
            report.AppendLine(exception.ToString());
        }

        report.AppendLine();
        report.AppendLine("[Shaders]");
        shaderOk = CompileShader(report, "VS", "VSMain", "vs_5_0");
        shaderOk &= CompileShader(report, "PS", "PS", "ps_5_0");

        try
        {
            if (device is not null)
            {
                context?.ClearState();
            }
        }
        catch
        {
            // Cleanup only.
        }
        finally
        {
            dcompDevice?.Dispose();
            context?.Dispose();
            device?.Dispose();
        }

        report.AppendLine();
        report.AppendLine("[Summary]");
        report.AppendLine($"D3D11 hardware + BGRA device: {(d3dOk ? "PASS" : "FAIL")}");
        report.AppendLine($"HLSL vs_5_0/ps_5_0 compile: {(shaderOk ? "PASS" : "FAIL")}");
        report.AppendLine($"DirectComposition from DXGI device: {(dcompOk ? "PASS" : "FAIL")}");
        report.AppendLine(
            $"RESULT: {(d3dOk && shaderOk && dcompOk ? "PASS" : "FAIL")}");

        var exitCode = d3dOk && shaderOk && dcompOk ? 0 : 1;
        var tempPath = Path.Combine(Path.GetTempPath(), "zenless-gpu-probe.txt");
        try
        {
            File.WriteAllText(tempPath, report.ToString(), Utf8NoBom);
        }
        catch (Exception exception)
        {
            TryWriteConsole($"GPU probe could not write {tempPath}: {exception}{Environment.NewLine}");
        }

        report.AppendLine();
        report.AppendLine($"Report file: {tempPath}");
        TryWriteConsole(report.ToString());
        return exitCode;
    }

    private static bool CompileShader(
        StringBuilder report,
        string label,
        string entryPoint,
        string profile)
    {
        Blob? code = null;
        Blob? errors = null;
        try
        {
            var result = Compiler.Compile(
                RevealShader.Source,
                entryPoint,
                "zenless-gpu-probe.hlsl",
                profile,
                out code,
                out errors);

            var errorText = errors?.AsString();
            if (result.Success && code is not null)
            {
                report.AppendLine(
                    $"{label} ({entryPoint}/{profile}): SUCCESS, " +
                    $"bytecode={(ulong)code.BufferSize} bytes");
                return true;
            }

            report.AppendLine(
                $"{label} ({entryPoint}/{profile}): FAILED, " +
                $"HRESULT=0x{result.Code:X8} ({result.Description})");
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                report.AppendLine("Compiler output:");
                report.AppendLine(errorText.Trim());
            }

            return false;
        }
        catch (Exception exception)
        {
            report.AppendLine(
                $"{label} ({entryPoint}/{profile}): EXCEPTION " +
                $"{exception.GetType().Name}: {exception.Message}");
            report.AppendLine(exception.ToString());
            return false;
        }
        finally
        {
            code?.Dispose();
            errors?.Dispose();
        }
    }

    private static string GetAssemblyVersion(Type type)
    {
        var assembly = type.Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return informational ?? assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private static int TryGetSessionId()
    {
        try
        {
            return Process.GetCurrentProcess().SessionId;
        }
        catch
        {
            return -1;
        }
    }

    private static void TryWriteConsole(string text)
    {
        try
        {
            if (!NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS))
            {
                return;
            }

            try
            {
                using var stream = Console.OpenStandardOutput();
                using var writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = true };
                writer.Write(text);
                writer.Flush();
            }
            finally
            {
                NativeMethods.FreeConsole();
            }
        }
        catch
        {
            // The report file is authoritative.
        }
    }
}
