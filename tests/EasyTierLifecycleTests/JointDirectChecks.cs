using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ManagedProof;

internal static class JointDirectChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var a=IPAddress.Parse("1.1.1.1");
        var b=IPAddress.Parse("8.8.8.8");
        var samples=new IPEndPoint[]{new(a,40000),new(b,42001),new(a,40002),new(b,42003)};
        using var udp=ManagedStun.Bind();
        int index=0;
        Task<ManagedStun.Result> Sample(int shard) => ManagedStun.DiscoverCore(udp,CancellationToken.None,false,2000,1500,
            _=>Task.FromResult(samples),_=>Task.FromResult<IPEndPoint?>(null),
            (_,_)=>Task.FromResult(new ManagedStun.Result(samples[index++],0)),
            ()=>null,(_,_)=>Task.FromResult<ManagedUpnp.Lease?>(null),shard);
        var baseline = await Sample(-1);
        check(index == 2 && baseline.Samples.SequenceEqual(samples.Take(2)),
            "legacy and reduced probes keep the original two observations for different exits");
        index = 0;
        var result = await Sample(0);
        check(result.NatKind==NatMappingKind.MultiExit && result.Samples.SequenceEqual(samples),
            "four synthetic STUN mappings preserved across two exits");
        int calls=0;
        var rotated=await ManagedStun.DiscoverCore(udp,CancellationToken.None,false,2000,1500,
            _=>Task.FromResult(samples),_=>Task.FromResult<IPEndPoint?>(null),
            (server,_)=>
            {
                calls++;
                if(calls==3) throw new OperationCanceledException();
                return Task.FromResult(new ManagedStun.Result(server,0));
            },()=>null,(_,_)=>Task.FromResult<ManagedUpnp.Lease?>(null),shard:1);
        check(rotated.Samples.SequenceEqual(samples.Take(3)),
            "one slow extra shard cannot erase earlier or subsequent mappings");
        var learn=new DirectDrift();
        check(learn.Learn([samples[0],samples[2]],100)==0 && learn.Learn([samples[1]],200)==0 &&
            learn.Learn([new(a,49000),new(a,49002)],300)==2 && learn.Learn([samples[0]],400)==2,
            "per exit drift requires two matching within-socket observations");
        check(learn.Learn([samples[0]],310000)==0,"historical drift expires");
        var ext=new DirectExits(50234,[(samples[0],2),(samples[1],-3)]);
        var wire=ext.Encode();
        check(DirectExits.Decode(wire) is {TcpPort:50234} decoded && decoded.Rows.SequenceEqual(ext.Rows),
            "joint offer round trip");
        var other=new DirectExits(50123,[]).Encode();
        byte[] salt=RandomNumberGenerator.GetBytes(32);
        var binding=DirectExits.Bind(salt,false,wire,other);
        check(binding.SequenceEqual(DirectExits.Bind(salt,true,other,wire)) &&
            !binding.SequenceEqual(DirectExits.Bind(salt,true,wire,other)),
            "both roles bind identical ordered candidate lists");
        other[3]^=1;
        check(!binding.SequenceEqual(DirectExits.Bind(salt,false,wire,other)),
            "changed TCP offer cannot retain the negotiation transcript");
        foreach(int offset in new[]{0,1,4,10,63})
        {
            var bad=wire.ToArray();bad[offset]=(byte)127;
            check(DirectExits.Decode(bad)==null,"reject bad joint offer field "+offset);
        }
        check(DirectExits.Capable(DirectExits.Hello(true)) && !DirectExits.Capable(new byte[16]),
            "legacy hello carries no extended offer");
        var list=samples.ToList();
        DirectExits.AddPredictions(list,ext.Rows);
        check(list.Count<=samples.Length+12 && list.Skip(4).Any(e=>e.Address.Equals(a)) &&
            list.Skip(4).Any(e=>e.Address.Equals(b)) && list.Distinct().Count()==list.Count,
            "predictions share one fixed budget across exits");
        var choice=new DirectChoice();
        var fast=new PathQuality(35,2,0,10);
        var slow=new PathQuality(95,8,0,10);
        check(!choice.Choose(1,true,slow,true,fast) && !choice.Choose(1400,true,slow,true,fast)
            && choice.Choose(1600,true,slow,true,fast),"switch after sustained TCP advantage");
        check(!choice.Choose(1650,true,slow,false,fast) && choice.Choose(1700,false,fast,true,slow),
            "immediate failover in either direction");
        var stable=new DirectChoice();
        check(stable.Choose(10,false,slow,true,fast) && stable.Choose(20,true,fast,true,fast) &&
            !stable.Choose(1600,true,fast,true,fast),"equal quality favors UDP after hysteresis");
        await CheckFrames(check,true);
        await CheckFrames(check,false);
    }

    // Use connected loopback sockets. The public addresses above and below
    // are logical candidate fixtures only, never contacted.
    private static async Task CheckFrames(Action<bool,string> check,bool matching)
    {
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var timeout=new CancellationTokenSource(5000);
        var ct=timeout.Token;
        using var client=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndpoint,ct);
        using var server=await listener.AcceptSocketAsync(ct);
        var key=RandomNumberGenerator.GetBytes(32);
        var epoch=RandomNumberGenerator.GetBytes(32);
        var logical=new IPEndPoint(IPAddress.Parse("1.1.1.1"),48000);
        var received=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var left=new DirectTcp(new(client,logical),key,epoch,false,(_,_)=>Task.FromResult(true),ct);
        await using var right=new DirectTcp(new(server,logical),key,matching?epoch:RandomNumberGenerator.GetBytes(32),true,
            (p,_)=>Task.FromResult(received.TrySetResult(p)),ct);
        if(!matching)
        {
            while(!left.Finished && !right.Finished) await Task.Delay(20,ct);
            check(!left.Ready(Environment.TickCount64) && !right.Ready(Environment.TickCount64) &&
                !received.Task.IsCompleted,"wrong TCP epoch never admits payloads");
            return;
        }
        while(!left.Ready(Environment.TickCount64) || !right.Ready(Environment.TickCount64)) await Task.Delay(10,ct);
        var bytes=RandomNumberGenerator.GetBytes(1212);
        check(left.Send(bytes) && (await received.Task.WaitAsync(ct)).SequenceEqual(bytes),
            "loopback TCP validates both directions and delivers a full encrypted game frame");
    }
}
