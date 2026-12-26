using ManagedProof;
using Sts2LanConnect.Scripts;

internal static class RelayLearningChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const long utc=1700000000;
        string key=RelayLearning.Key(new Uri("wss://example.invalid:8080/relay?room=hidden"));
        check(key==RelayLearning.Key(new Uri("wss://example.invalid:8080/relay?different")) &&
            key!=RelayLearning.Key(new Uri("tcp://example.invalid:8080/relay")),"history ignores query credentials but distinguishes protocols");
        var data=WorkshopStorage.Data;
        data.WriteText(RelayLearning.FileName,"bad\n"+key+" 1699999999 999 50");
        var history=new RelayLearning();
        history.Tick(utc,0);
        check(history.Prior(key,utc)==0,"malformed history ignored");
        for(int i=0;i<7;i++)history.Record(key,utc,true,0);
        check(history.Prior(key,utc)==40,"failure history has a hard ceiling");
        data.RejectWrite=true;
        history.Tick(utc,1,true);
        data.RejectWrite=false;
        history.Tick(utc,2,true);
        string text=data.ReadText(RelayLearning.FileName)!;
        check(text.StartsWith(key+" ") && !text.Contains("hidden") && !text.Contains("example"),
            "history retries storage failure and saves only opaque keys and numeric fields");
        var restored=new RelayLearning();
        restored.Tick(utc,3);
        check(restored.Prior(key,utc)==40 && restored.Prior(key,utc+86400*7)==0 &&
            restored.Prior(key,utc-10)==0,"history survives restart, expires, rejects future dates");
        restored.Record(key,utc+60,false,40);
        check(restored.Prior(key,utc+60)==31,"healthy sample reduces historical penalty");
        for(int i=0;i<150;i++) restored.Record(i.ToString("X24"),utc+100+i,true,0);
        restored.Tick(utc+260,30,true);
        check(data.ReadText(RelayLearning.FileName)!.Split('\n').Length==128,"history has bounded storage");
        data.Delete(RelayLearning.FileName);

        int polls=0;
        for(int i=0;i<12;i++)
        {
            var s=new ProbeSchedule();
            check(Enumerable.Range(0,16).All(t=>s.Due(t*250,t,i,true,true,false,false,false)),
                $"lane {i} probes during startup without a preferred default");
            int count=Enumerable.Range(0,60).Count(t=>s.Due(5000+500*t,t,i,true,true,i<2,i==2,false));
            check(count==(i<2?60:i==2?30:24),$"lane {i} tiered polling and staggered sweep");
            polls+=count;
        }
        check(polls==366,"12 healthy paths consume fewer than the former 420 probe slots per 30 seconds");
        var schedule=new ProbeSchedule();
        schedule.Due(0,0,0,false,false,false,false,false);
        check(schedule.Due(5000,7,0,false,false,false,false,false) && schedule.Tier==ProbeTier.Recovery,
            "lost backup immediately restores full-rate discovery");
        check(!schedule.Due(5500,8,0,true,true,false,false,true) &&
            schedule.Due(6000,9,0,true,true,true,false,true),"busy queues defer cold probes, hot probes survive");
        check(schedule.Due(6500,1,0,false,true,false,false,false) && schedule.Tier==ProbeTier.Sweep,
            "periodic sweep retests an unconfirmed cold lane");

        var chooser=new PathSelection();
        PathQuality?[] paths=[new(10,0,0,9),new(40,0,0,9),new(59,0,0,9),null];
        chooser.Update(paths,RoutingMode.Automatic,0,shared:2);
        check(chooser.Plan==(0,2,1),"room tiebreak promotes only a close backup and preserves reserve");
        paths[2]=new(61,0,0,9);
        chooser.Update(paths,RoutingMode.Automatic,500,shared:2);
        check(chooser.Plan==(0,1,2),"expensive shared lane cannot override local backup");
        paths[2]=null;
        chooser.Update(paths,RoutingMode.Automatic,1000,shared:2);
        check(chooser.Plan==(0,1,-1),"missing shared lane never participates");
        paths[2]=new(40,0,0,9);paths[3]=new(45,0,0,9);
        chooser.Update(paths,RoutingMode.Automatic,1500,shared:2);
        check(chooser.Plan.Backup==3,"room tiebreak preserves direct backup");
        var host=new RoomRouting();
        var receiver=new RoomRouting();
        RoomRouting.Row[] rows=[new(27,true,false,35,1,0,0,1,2),new(8,false,false,0,0,0,0,0,2)];
        var report=host.Encode(rows,true);
        var companion=host.BackupFrame(27);
        check(!receiver.AcceptBackup(companion,utc) && receiver.Receive(report,true,utc) &&
            !receiver.AcceptBackup(host.BackupFrame(8),utc) && !receiver.AcceptBackup(host.BackupFrame(1),utc) &&
            !receiver.AcceptBackup(companion.AsSpan(0,7),utc),"reject missing report, unavailable, unknown and truncated hints");
        check(!receiver.AcceptBackup(host.BackupFrame(27,27,27),utc) &&
            !receiver.AcceptBackup(host.BackupFrame(27,8),utc),"invalid hot plans do not authorize cold scheduling");
        check(receiver.AcceptBackup(companion,utc) && receiver.Common(utc)==27 &&
            !receiver.AcceptBackup(companion,utc) && receiver.Common(utc+35000)==-1,"backup hint accepted once and expires");
        check(receiver.Receive(host.Encode(rows,true),true,utc+1500) && receiver.Common(utc+1500)==-1 && !receiver.HasPlan(utc+1500) &&
            !receiver.AcceptBackup(companion,utc+1500),"new v1 report clears stale recommendation even without companion");
    }
}
