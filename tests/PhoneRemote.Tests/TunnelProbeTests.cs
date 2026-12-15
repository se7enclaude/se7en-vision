using PhoneRemote.Tunnel;
using Xunit;

namespace PhoneRemote.Tests;

public class TunnelProbeTests
{
    [Fact]
    public void NxDomainIsNotResolved() =>
        Assert.Null(TunnelProbe.ParseDnsJson("""{"Status":3,"Question":[{"name":"a.trycloudflare.com","type":1}]}"""));

    [Fact]
    public void FirstARecordIsUsed() =>
        Assert.Equal("104.16.231.132", TunnelProbe.ParseDnsJson(
            """{"Status":0,"Answer":[{"name":"a","type":5,"data":"b."},{"name":"b","type":1,"data":"104.16.231.132"},{"name":"b","type":1,"data":"104.16.230.132"}]}""")?.ToString());

    [Fact]
    public void EmptyOrBrokenAnswersAreIgnored()
    {
        Assert.Null(TunnelProbe.ParseDnsJson("""{"Status":0}"""));
        Assert.Null(TunnelProbe.ParseDnsJson("not json"));
    }
}
