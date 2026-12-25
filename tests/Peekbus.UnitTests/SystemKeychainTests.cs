using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class SystemKeychainTests
{
    private const string Switch = "PEEKBUS_TEST_KEYCHAIN";

    [Theory]
    [InlineData("plain-password")]
    [InlineData("Endpoint=sb://shop.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=bWFkZSB1cA==")]
    [InlineData("  spaces, κωδικός, 密码 and 🔑  ")]
    [InlineData("two\nlines\n")]
    public void A_secret_comes_back_exactly_and_can_be_replaced_and_deleted(string secret)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(Switch) == "1", $"Uses the real keychain of this computer. Set {Switch}=1 to run it.");
        var store = SecretStore.ForThisSystem();
        var id = $"test-{Guid.NewGuid():N}";
        var other = $"test-{Guid.NewGuid():N}";
        try
        {
            store.Save(id, "first");
            store.Save(other, "other");
            store.Save(id, secret);
            Assert.Equal(secret, store.Read(id));
            store.Delete(id);
            Assert.Throws<SecretStoreException>(() => store.Read(id));
            store.Delete(id);
            Assert.Equal("other", store.Read(other));
        }
        finally
        {
            store.Delete(id);
            store.Delete(other);
        }
    }
}
