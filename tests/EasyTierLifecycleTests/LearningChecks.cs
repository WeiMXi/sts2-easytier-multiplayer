using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ManagedProof;
using Sts2LanConnect.Scripts;

internal static class LearningChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var rate=new ExitRate();
        check(rate.Observe(100,100,3)==0 && rate.Observe(300,200,4)==0 &&
            rate.Observe(600,300,5)==10,"fit allocation step separately from elapsed time");
        var ep=new IPEndPoint(IPAddress.Parse("8.8.8.8"),40000);
        check(ExitRate.Project(ep,10,500).Port==40005 && ExitRate.Project(ep,-10,2500).Port==39984 &&
            ExitRate.Project(ep,10,3001)==ep,"clamp and expire drift");
        check(rate.Observe(900,300,-5)==0 && rate.Observe(400000,100,-3)==0,"discard reversed and stale rates");
        var offer=new DirectExits(46001,[(ep,2)]){TcpAddress=IPAddress.Parse("1.1.1.1"),Rates=[-10],Ages=[120]};
        var raw=offer.Encode(true);
        check(raw.Length==64 && DirectExits.Decode(raw,true) is {Rates:[-10],Ages:[120]} decoded &&
            decoded.TcpAddress!.Equals(offer.TcpAddress),"TCP and UDP may use different public exits");
        check(DirectExits.Decode(raw)==null && DirectExits.Decode(offer.Encode()) is {TcpAddress:null}
            && !DirectExits.Modern(DirectExits.Hello(true,false)),"legacy negotiation has no new fields");
        raw[37]=33;
        check(DirectExits.Decode(raw,true)==null,"invalid drift rejected");
        raw[37]=0; raw[33]=10;
        check(DirectExits.Decode(raw,true)==null,"private TCP exit rejected");
        var learned=new DirectLearning();
        learned.Record(2,100,true);
        check(learned.Preference(2,101)==DirectPreference.Neutral,"single success insufficient");
        learned.Record(2,105,true);
        learned.Tick(110,100,true);
        var saved=new DirectLearning();
        saved.Tick(111,110,true);
        check(saved.Preference(2,112)==DirectPreference.Tcp && saved.Preference(3,112)==DirectPreference.Neutral &&
            saved.Preference(2,604905)==DirectPreference.Neutral,"history reload, isolation and expiry");
        var pref=new DirectChoice(DirectPreference.Tcp);
        var udp=new PathQuality(51,2,0,10);
        var tcp=new PathQuality(35,2,0,10);
        check(!pref.Choose(100,true,udp,true,tcp) && pref.Choose(1700,true,udp,true,tcp) &&
            !pref.Choose(1800,true,udp,false,tcp),"history retains hysteresis and never overrides availability");
        var digest=new NetworkDigest();
        for(int i=0;i<2;i++)digest.Observe("managed.relay.interrupted proto=wss up_ms=30001 endpoint=10.1.2.3");
        digest.Observe("direct.tcp.discovery result=translated elapsed_ms=10");
        digest.Observe("direct.joint timing=True local_tcp_mapped=True shifted=1 pair=secret");
        digest.Observe("direct.stable proto=tcp samples=5");
        string summary=digest.Report();
        check(summary.Contains("约 30 秒") && summary.Contains("实测 1/1") && summary.Contains("修正 1 轮") &&
            summary.Contains("发送实测映射 1 轮") && summary.Contains("UDP 0 / TCP 1") && !summary.Contains("secret") && !summary.Contains("10.1.2.3"),
            "report uses counters only");
        using var timeout=new CancellationTokenSource(5000);
        var token=timeout.Token;
        using var peer=new TcpListener(IPAddress.Loopback,0);
        peer.Start();
        using var held=DirectTcp.Reserve(true) ?? throw new Exception("cannot bind shared TCP socket");
        int port=((IPEndPoint)held.LocalEndPoint!).Port;
        for(int test=0;test<3;test++)
        {
            using var server=new TcpListener(IPAddress.Loopback,0);
            server.Start();
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
            var read=TcpMapping.Exchange(port,(IPEndPoint)server.LocalEndpoint,stop.Token);
            using var incoming=await server.AcceptSocketAsync(token);
            check(((IPEndPoint)incoming.RemoteEndPoint!).Port==port,"TCP discovery uses reserved port");
            using var stream=new NetworkStream(incoming);
            byte[] reply=new byte[32];
            await stream.ReadExactlyAsync(reply.AsMemory(0,20),token);
            if(test==2)
            {
                stop.Cancel();
                try { await read; throw new Exception("read not cancelled"); }
                catch(OperationCanceledException) { check(true,"silent server can be cancelled"); }
                break;
            }
            reply[0]=1;reply[3]=12;reply[21]=0x20;reply[23]=8;reply[25]=1;
            if(test==1)reply[8]^=1;
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(26),(ushort)(46001^0x2112));
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(28),0x01010101u^0x2112A442u);
            await stream.WriteAsync(reply.AsMemory(0,9),token);
            await stream.WriteAsync(reply.AsMemory(9),token);
            var answer=await read;
            check(test==0 ? answer?.ToString()=="1.1.1.1:46001" : answer==null,"fragmented STUN reply and transaction matching");
        }
        await held.ConnectAsync(peer.LocalEndpoint,token);
        using var connected=await peer.AcceptSocketAsync(token);
        check(((IPEndPoint)connected.RemoteEndPoint!).Port==port,"peer dial survives STUN cancellation");
    }
}
