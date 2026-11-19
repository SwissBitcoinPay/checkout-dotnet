using System;
using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The suite runs once per supported runtime (.NET 8, 9, 10 and 11: ./check.sh and CI run each target
/// of the test project), always against the library's one build, for net8.0.
/// </summary>
public sealed class RuntimeTests
{
    [Fact]
    public void Runs_the_library_built_for_net8_on_the_runtime_of_its_target()
    {
#if NET11_0
        const int Expected = 11;
#elif NET10_0
        const int Expected = 10;
#elif NET9_0
        const int Expected = 9;
#else
        const int Expected = 8;
#endif
        Assert.Equal(Expected, Environment.Version.Major);
        Assert.Equal(".NETCoreApp,Version=v8.0", typeof(SattlemeClient).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName);
        Assert.Equal("1.0.0", typeof(SattlemeClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]);
    }
}
