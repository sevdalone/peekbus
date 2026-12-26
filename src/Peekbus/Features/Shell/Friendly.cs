using Azure;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Peekbus.Platform;

namespace Peekbus.Features.Shell;

internal static class Friendly
{
    public static bool Expected(Exception failure) => failure is
        ServiceBusException or RequestFailedException or AuthenticationFailedException or UnauthorizedAccessException or
        SecretStoreException or InvalidOperationException or NotSupportedException or FormatException or ArgumentException or TimeoutException or
        IOException or System.Net.Sockets.SocketException or AggregateException;

    public static string Explain(Exception failure) => failure switch
    {
        RequestFailedException { Status: 401 or 403 } or UnauthorizedAccessException =>
            "Azure refused access. Listing entities needs a connection string with Manage rights, or the Azure Service Bus Data Owner role.",
        RequestFailedException { Status: 0 } or System.Net.Sockets.SocketException =>
            "Can’t reach this namespace. Check your network, VPN and the namespace name.",
        ServiceBusException { Reason: ServiceBusFailureReason.ServiceCommunicationProblem } =>
            "Can’t reach this namespace. Check your network and VPN. If your network blocks Service Bus, tick Port 443 for this connection in Settings.",
        ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound } => "This entity no longer exists. Refresh to update the list.",
        AuthenticationFailedException => "Microsoft sign-in didn’t finish. Try again, or run az login first.",
        AggregateException { InnerException: { } inner } => Explain(inner),
        _ => failure.Message.Split('\n', 2)[0].Trim(),
    };
}
