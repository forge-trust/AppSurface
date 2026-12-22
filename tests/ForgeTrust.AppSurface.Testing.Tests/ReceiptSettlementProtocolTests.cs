using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class ReceiptSettlementProtocolTests
{
    [Theory]
    [InlineData("execution-1", "nonce-2", "execution-1|nonce-2")]
    [InlineData(" execution ", " nonce ", " execution | nonce ")]
    [InlineData("execution-1", "", "execution-1|")]
    public void FormatStopMarker_PreservesTheExactWireFormat(string executionId, string nonce, string expected)
        => Assert.Equal(expected, ReceiptSettlementProtocol.FormatStopMarker(executionId, nonce));
}
