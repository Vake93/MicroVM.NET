using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MicroVM.Agent;
using MicroVM.Debug;
using MicroVM.OpenVmm;

namespace MicroVM.UnitTests.Hosting;

public class HostPlatformTests
{
    public static readonly TheoryData<Assembly> SharedAssemblies =
    [
        typeof(LinuxVm).Assembly,
        typeof(BlobStore).Assembly,
        typeof(OpenVmmBackend).Assembly,
        typeof(AgentProtocol).Assembly,
        typeof(ShellVm).Assembly,
    ];

    /// <summary>
    /// What differs between host operating systems belongs in <see cref="IHostPlatform"/> (SPEC D12), so only
    /// MicroVM.Hosting may ask which one this is or call into it.
    /// </summary>
    [Theory]
    [MemberData(nameof(SharedAssemblies))]
    public void OnlyTheHostPlatformsKnowTheOperatingSystem(Assembly assembly) =>
        Assert.Empty(OsChecks(assembly));

    /// <summary>The check above does find them where they are.</summary>
    [Fact]
    public void OsChecksAreFoundInTheHostPlatforms()
    {
        List<string> found = OsChecks(typeof(IHostPlatform).Assembly);
        Assert.Contains("OperatingSystem.IsWindows", found);
        Assert.Contains("Environment.get_OSVersion", found);
        Assert.Contains("SupportedOSPlatformAttribute..ctor", found);
        Assert.Contains("NativeLibrary.TryLoad", found);
        Assert.Contains(found, name => name.StartsWith("P/Invoke", StringComparison.Ordinal));
    }

    [Fact]
    public void TheRuntimeIdNamesThisHost()
    {
        string os =
            OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";
        string cpu = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        Assert.Equal($"{os}-{cpu}", HostPlatforms.Current.RuntimeId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // as an older version, or another program, may have left it
    [SupportedOSPlatform("linux")] // for the analyzer; the guard below skips it elsewhere
    [SupportedOSPlatform("macos")]
    public void TheImageCacheIsClosedToOtherUsers(bool exists)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        string parent = Directory.CreateTempSubdirectory("microvm-cache-").FullName;
        try
        {
            string root = Path.Combine(parent, "microvm");
            if (exists)
            {
                Directory.CreateDirectory(root);
                File.SetUnixFileMode(root, (UnixFileMode)0x1ED); // 0755
            }
            _ = new BlobStore(root, HostPlatforms.Current.CreateUserDirectory);
            Assert.Equal(UnixHost.OwnerOnly, File.GetUnixFileMode(root));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static List<string> OsChecks(Assembly assembly)
    {
        using PEReader file = new(File.OpenRead(assembly.Location));
        MetadataReader metadata = file.GetMetadataReader();
        List<string> found = [];
        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference)
                continue;
            TypeReference type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            string name = $"{metadata.GetString(type.Name)}.{metadata.GetString(member.Name)}";
            if (
                name.StartsWith("OperatingSystem.", StringComparison.Ordinal)
                || name.StartsWith("NativeLibrary.", StringComparison.Ordinal)
                // An attribute lets a method use one system's API without a check.
                || name.StartsWith("SupportedOSPlatform", StringComparison.Ordinal)
                || name.StartsWith("UnsupportedOSPlatform", StringComparison.Ordinal)
                || name
                    is "Environment.get_OSVersion"
                        or "RuntimeInformation.IsOSPlatform"
                        or "RuntimeInformation.get_OSDescription"
                        or "RuntimeInformation.get_RuntimeIdentifier"
                        or "Marshal.GetDelegateForFunctionPointer"
            )
                found.Add(name);
        }
        foreach (MethodDefinitionHandle handle in metadata.MethodDefinitions)
        {
            MethodDefinition method = metadata.GetMethodDefinition(handle);
            if (method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                found.Add($"P/Invoke {metadata.GetString(method.Name)}");
        }
        return found;
    }
}
