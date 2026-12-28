namespace Sts2LanConnect.Scripts;

// Only retain counts, never diagnostic text, names or endpoints. Counts refer
// to one local attempt and can include several peers on a host.
internal sealed class NetworkDigest
{
    private int tcpRelay,wss,periodic,other,reopened,recoveries,waits;
    private int timeouts,skipped,used;
    private int mappings,translated,measured,rounds,corrected,tcp,udp,retries;
    private int windows,spikes,peak,peakRtt,lossSamples,highSamples;
    private readonly object gate=new();

    internal void Observe(string line)
    {
        int end=line.IndexOf(' ');
        ReadOnlySpan<char> name=end<0?line.AsSpan():line.AsSpan(0,end);
        lock(gate)
        {
            switch(name)
            {
                case "managed.relay.interrupted":
                    if(line.Contains(" proto=wss ",StringComparison.Ordinal))
                    {
                        wss++;
                        int pos=line.IndexOf(" up_ms=",StringComparison.Ordinal);
                        if(pos<0)break;
                        var tail=line.AsSpan(pos+7);
                        int len=tail.IndexOf(' ');
                        if(int.TryParse(len<0?tail:tail[..len],out int ms) && ms is >=28000 and <=32000)periodic++;
                    }
                    else if(line.Contains(" proto=tcp ",StringComparison.Ordinal))tcpRelay++;
                    else other++;
                    break;
                case "managed.relay.reopened": reopened++;break;
                case "game.recovery.waiting": waits++;break;
                case "game.recovery.recovered": recoveries++;break;
                case "direct.tcp.skipped": skipped++;break;
                case "direct.tcp.discovery":
                    mappings++;
                    if(line.Contains(" result=timeout ",StringComparison.Ordinal))timeouts++;
                    if(line.Contains(" result=translated ",StringComparison.Ordinal)){translated++;measured++;}
                    else if(line.Contains(" result=preserved ",StringComparison.Ordinal))measured++;
                    break;
                case "direct.joint":
                    rounds++;
                    if(line.Contains(" local_tcp_mapped=True ",StringComparison.Ordinal))used++;
                    if(line.Contains(" shifted=",StringComparison.Ordinal) &&
                        !line.Contains(" shifted=0 ",StringComparison.Ordinal))corrected++;
                    break;
                case "direct.retry": retries++;break;
                case "direct.stable":
                    if(line.Contains(" proto=tcp ",StringComparison.Ordinal))tcp++;
                    if(line.Contains(" proto=udp ",StringComparison.Ordinal))udp++;
                    break;
            }
        }
    }
    internal void Quality(EasyTierDiagnostics.QualityRecord row)
    {
        lock(gate)
        {
            windows++;
            if(row.HighLoss>0)spikes++;
            peak=Math.Max(peak,row.MaxLossBp);
            peakRtt=Math.Max(peakRtt,row.MaxRtt);
            lossSamples+=row.LossCount;
            highSamples+=row.HighLoss;
        }
    }

    internal string Report()
    {
        lock(gate)
        {
            var text=new System.Text.StringBuilder("本次连接诊断归纳（本机所有成员合计）");
            text.Append($"\n中继中断 WSS {wss} 次（28–32 秒内 {periodic} 次） · TCP {tcpRelay} 次 · 其他 {other} 次 · 重开 {reopened} 次");
            text.Append($"\n直连协商完成 {rounds} 轮 · 稳定验证 UDP {udp} / TCP {tcp} · 安排重试 {retries} 次 · 漂移修正 {corrected} 轮");
            text.Append($"\nTCP 映射实测 {measured}/{mappings} 次 · 端口变化 {translated} 次 · 超时 {timeouts} 次 · 跳过 {skipped} 次 · 完成协商并发送实测映射 {used} 轮\n心跳等待 {waits} 次、恢复 {recoveries} 次");
            if(windows>0 && peakRtt>0)text.Append($"\n游戏 RTT 峰值 {peakRtt} ms");
            if(lossSamples>0)
                text.Append($"\n心跳丢包指标峰值 {peak/100d:F2}% · 达到 10% 的采样 {highSamples}/{lossSamples} · 涉及 {spikes}/{windows} 个窗口（不代表实际流量丢包率）");
            else text.Append("\n暂无有效心跳丢包采样");
            if(periodic>=2)text.Append("\n多次 WSS 连接在约 30 秒时中断，建议按节点对照保活组与存活时间。");
            if(mappings>=2 && measured==0)text.Append("\nTCP 映射尚未测得，请对照发现超时与服务可达性，不能由此判定 TCP 被封锁。");
            if(rounds>=3 && udp+tcp==0)text.Append("\n尚无持续稳定的直连记录，建议保留中继并核对双方候选与应答。");
            if(udp+tcp>0)text.Append("\n已有稳定直连记录，实际是否选用请查看 F9 路由。");
            return text.ToString();
        }
    }
}
