using Sattleme.Checkout.Spec;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The pinned copy of the specification (spec/, PORTING.md of checkout-spec): every file of
/// spec/PIN.json is there with its SHA-256, and nothing else. It changes only by taking a newer
/// version of checkout-spec (dotnet run --project tools/Sattleme.Checkout.Spec -- import &lt;clone&gt;),
/// never by hand.
/// </summary>
public sealed class SpecPinTests
{
    [Fact]
    public void Spec_is_the_copy_PIN_json_pins() => Assert.Empty(SpecCopy.Check(Vectors.SpecDir));
}
