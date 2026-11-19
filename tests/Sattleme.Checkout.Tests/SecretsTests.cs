using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;
using Links = Sattleme.Checkout.Internal.Checkout;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The key and every key derived from it stay out of messages, logs, strings, debugger views and
/// JSON (SPEC.md §27; PORTING.md, "Pitfalls", Secrets): the CoinGecko key and the merchant's
/// Lightning address too, which the package never returns.
/// </summary>
public sealed class SecretsTests : MerchantTest
{
    private static bool IsSecretName(string name) =>
        !name.Contains("Public", StringComparison.Ordinal) && (name.EndsWith("Key", StringComparison.Ordinal) || name.Contains("Secret", StringComparison.Ordinal));

    private static PropertyInfo[] PropertiesOf(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

    [Fact]
    public void Hides_every_key_and_secret_from_the_debugger()
    {
        var shown = typeof(SattlemeClient).Assembly.GetTypes()
            .SelectMany(type => PropertiesOf(type).Select(property => (Type: type, Property: property)))
            .Where(pair => (pair.Property.PropertyType == typeof(byte[]) || pair.Property.PropertyType == typeof(string)) && IsSecretName(pair.Property.Name))
            .Where(pair => pair.Property.GetCustomAttribute<DebuggerBrowsableAttribute>()?.State != DebuggerBrowsableState.Never)
            .Select(pair => $"{pair.Type.Name}.{pair.Property.Name}")
            .ToList();
        Assert.Empty(shown);
    }

    [Fact]
    public void Writes_no_secret_in_the_strings_a_record_type_makes()
    {
        // A record writes every property in its ToString, whatever the debugger attributes: none of
        // them holds a secret as text (bytes print as their type's name).
        var records = typeof(SattlemeClient).Assembly.GetTypes()
            .Where(type => type.GetMethod("<Clone>$") is not null)
            .SelectMany(type => PropertiesOf(type).Where(property => property.PropertyType == typeof(string) && IsSecretName(property.Name)).Select(property => $"{type.Name}.{property.Name}"))
            .ToList();
        Assert.Empty(records);
    }

    [Fact]
    public void Writes_no_secret_in_the_strings_of_what_holds_one()
    {
        var registry = new Registry(TestMerchant.Bytes(3), Merchant.Reader);
        var sale = Derive.SaleOf(Merchant.IntegrationKey, registry, "S-1");
        var rest = Derive.RestKeys(Merchant.IntegrationKey, "S-1", FakeChain.DepositAddress(1), 1_791_379_180);
        var seen = Witnesses.SeenOf(Merchant.IntegrationKey);
        var linkKey = TestMerchant.Bytes(8);
        var url = Links.Url("https://pay.example", Secp256k1.PublicKeyOf(TestMerchant.Bytes(7)), linkKey, ["wss://relay.example"]);
        var fragment = Links.ParseFragment(url[url.IndexOf('#', StringComparison.Ordinal)..]);
        var channel = IntegrationChannel.Parse(TestMerchant.JsonOf(Merchant.ChannelValue(100)), 100)!;
        var secrets = new[]
        {
            Text.Hex(Merchant.IntegrationKey), Text.Hex(Merchant.RegistryKey), Text.Hex(sale.Key), Text.Hex(sale.SecretKey), Text.Hex(sale.InnerKey),
            Text.Hex(rest.Key), Text.Hex(rest.SecretKey!), Text.Hex(rest.EncryptionKey), Text.Hex(seen.SecretKey), Text.Hex(seen.AddressKey),
            Text.Hex(seen.EncryptionKey), Text.Hex(linkKey), TestMerchant.LightningAddress, "demo-key",
        };
        var strings = new object[]
        {
            registry, sale, rest, seen, new RestReader(rest.Author, rest.Key), fragment, channel, IntegrationKey.Parse(Merchant.Key),
            new RateContext(new Http(null, 1000), "demo-key", Ct), Client(setup => setup with { CoinGeckoApiKey = "demo-key" }),
            new SattlemeClientOptions { Key = Merchant.Key, CoinGeckoApiKey = "demo-key" },
        }.Select(value => value.ToString()!).ToList();
        foreach (var text in strings)
        {
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase));
        }
        Assert.DoesNotContain(Merchant.Key.Split('.')[1], string.Concat(strings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Names_no_secret_nor_the_lightning_address_in_its_errors_and_warnings()
    {
        var logger = new ListLogger();
        var client = Client(setup => setup with { Logger = logger, CoinGeckoApiKey = "demo-key", RateSources = [RateSource.CoinGecko, RateSource.Kraken] });
        var errors = new List<Exception>();
        async Task Expect(Func<Task> call)
        {
            try
            {
                await call();
                Assert.Fail("No error");
            }
            catch (SattlemeException error)
            {
                errors.Add(error);
            }
        }
        // The Lightning address down, then answering without an invoice.
        Merchant.Override = url => url.Host == "breez.tips" ? new Answer(500, "down") : null;
        await Expect(() => client.CreateInvoiceAsync(new Order { Ref = "E-1", Sats = 100 }, Ct));
        Merchant.Override = url => url.AbsolutePath.EndsWith("/invoice", StringComparison.Ordinal) ? Answer.Json(new { status = "ERROR", reason = "no" }, 400) : null;
        await Expect(() => client.CreateInvoiceAsync(new Order { Ref = "E-2", Sats = 100 }, Ct));
        // The rate sources failing, the first one with the CoinGecko key.
        Merchant.Override = url => url.Host is "api.coingecko.com" or "api.kraken.com" ? new Answer(429, "slow down") : null;
        await Expect(() => client.CreateInvoiceAsync(new Order { Ref = "E-3", Fiat = new Price("1", "CHF") }, Ct));
        // Relays refusing, an invoice's verify URL down.
        Merchant.Override = null;
        var invoice = await client.CreateInvoiceAsync(new Order { Ref = "E-4", Sats = 100 }, Ct);
        foreach (var relay in Merchant.KeyRelays)
        {
            Merchant.Net.Get(relay).Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        }
        await Expect(() => client.CreateInvoiceAsync(new Order { Ref = "E-5", Sats = 100 }, Ct));
        Merchant.Override = url => url.AbsolutePath.Contains("/verify/", StringComparison.Ordinal) ? new Answer(503) : null;
        await Expect(() => client.GetStatusAsync(invoice, Ct));
        Assert.Equal(5, errors.Count);
        Assert.NotEmpty(logger.Messages);
        var texts = errors.Select(error => error.ToString()).Concat(logger.Messages).ToList();
        var secrets = new[]
        {
            Text.Hex(Merchant.IntegrationKey), Merchant.Key.Split('.')[1], Text.Hex(Merchant.RegistryKey), "demo-key",
            // The Lightning address's name: its host alone is named.
            "sattleme02c6047f94",
        };
        foreach (var text in texts)
        {
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase));
        }
        Assert.Contains(texts, text => text.Contains("breez.tips", StringComparison.Ordinal));
    }

    [Fact]
    public void Returns_no_lightning_address()
    {
        foreach (var type in new[] { typeof(Merchant), typeof(Invoice), typeof(DeclaredInvoice), typeof(SattlemeClient) })
        {
            Assert.DoesNotContain(type.GetProperties(), property => property.Name.Contains("LightningAddress", StringComparison.Ordinal));
        }
    }
}
