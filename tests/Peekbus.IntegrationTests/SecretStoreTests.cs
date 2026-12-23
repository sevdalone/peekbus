using Peekbus.Platform;

namespace Peekbus.IntegrationTests;

public class SecretStoreTests
{
    [Fact]
    public void The_system_keychain_keeps_replaces_and_forgets_a_secret()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PEEKBUS_TEST_KEYCHAIN") == "1", "Set PEEKBUS_TEST_KEYCHAIN=1 to use this computer's keychain.");
        var store = SecretStore.ForThisSystem();
        var id = $"test-{Guid.NewGuid():N}";
        try
        {
            store.Save(id, "Endpoint=sb://a/;key=ένα");
            store.Save(id, "Endpoint=sb://b/;key=δύο");
            Assert.Equal("Endpoint=sb://b/;key=δύο", store.Read(id));
        }
        finally
        {
            store.Delete(id);
        }
        Assert.ThrowsAny<Exception>(() => store.Read(id));
    }
}
