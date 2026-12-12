using System.Linq;
using System;using Sts2LanConnect.Scripts;
static void Assert(bool pass,string name){ if(!pass) throw new Exception(name); Console.WriteLine("PASS "+name); }
const ulong host=76561198012345678, invited=76561198087654321;
string key=EasyTierInviteWire.CreateTicket(), wrong=EasyTierInviteWire.CreateTicket();
string launch=EasyTierInviteWire.BuildLaunch(host,key);
Assert(EasyTierInviteWire.TryParseLaunch(launch,out ulong parsed,out string ticket)&&parsed==host&&ticket==key,"Steam connect string round trip");
Assert(!EasyTierInviteWire.TryParseLaunch("+connect_lobby "+host,out _,out _),"normal Steam lobby ignored");
Assert(!EasyTierInviteWire.TryParseLaunch(launch+" injection",out _,out _)&&!EasyTierInviteWire.TryParseLaunch(launch[..^1],out _,out _),"malformed tickets rejected");
var grant=new EasyTierInviteGrant(invited,key,0,600000);
Assert(!grant.MayReply(host,key,10)&&!grant.MayReply(invited,wrong,10),"different Steam identity and wrong ticket rejected");
Assert(grant.MayReply(invited,key,20)&&grant.MayReply(invited,key,100),"same sender gets bounded retry");
Assert(!grant.MayReply(invited,key,20020),"retry window expires");
Assert(!new EasyTierInviteGrant(invited,key,0,100).MayReply(invited,key,100),"unredeemed invitation expires");
Assert(EasyTierInviteWire.ReplyPrefix.Length+32+1+86<=EasyTierInviteWire.MaxPacket,"credential packet within size bound");

// Model three identities: a game-host Steam account, a current player's Steam account,
// and that player's friend, who is not required to be anyone else's friend.
const ulong inviter = 76561198056789012, currentPeer = 2, stalePeer = 3, uninvited = 76561198011111111;
bool connected = true;
bool IsActive(ulong peer) => connected && peer == currentPeer;
var delegates = new EasyTierDelegatedInvites();
Assert(delegates.Issue(stalePeer, invited, 0, IsActive) is null, "non-member cannot request delegated permission");
string delegated = delegates.Issue(currentPeer, invited, 0, IsActive)!;
string teamLaunch = EasyTierInviteWire.BuildDelegatedLaunch(inviter, host, delegated);
Assert(EasyTierInviteWire.TryParseDestination(teamLaunch, out var destination)
       && destination.Host == host && destination.Inviter == inviter && destination.Ticket == delegated,
       "delegated invite routes the inviter's Steam friend directly to the real host");
Assert(EasyTierInviteWire.TryParseArguments(
       ["SlayTheSpire2.exe", "+sts2et_guest", inviter.ToString(), host.ToString(), delegated], out var cold)
       && cold == destination, "cold launch accepts delegated invite");
Assert(EasyTierInviteWire.TryParseDestination(launch, out var direct)
       && direct.Inviter == host && direct.Host == host, "direct invitation remains compatible");
Assert(!EasyTierInviteWire.TryParseDestination(EasyTierInviteWire.BuildDelegatedLaunch(host, host, delegated), out _)
       && !EasyTierInviteWire.TryParseDestination(teamLaunch + " injected", out _)
       && !EasyTierInviteWire.TryParseDestination(teamLaunch.Replace(delegated, "42"), out _),
       "malformed delegated connect strings rejected");
Assert(delegates.CanAccept(invited, 1, IsActive) && !delegates.CanAccept(uninvited, 1, IsActive)
       && !delegates.MayReply(uninvited, delegated, 2, IsActive), "Steam session bound to designated recipient");
Assert(!delegates.MayReply(invited, key, 3, IsActive) && delegates.MayReply(invited, delegated, 4, IsActive),
       "a correlation nonce or another ticket is not a redeemable host grant");
Assert(delegates.MayReply(invited, delegated, 20003, IsActive)
       && !delegates.MayReply(invited, delegated, 20004, IsActive), "delegated credential retries are bounded");
string expiring = delegates.Issue(currentPeer, invited, 0, IsActive)!;
Assert(!delegates.MayReply(invited, expiring, 300000, IsActive), "delegated grant expires after five minutes");
string revoked = delegates.Issue(currentPeer, invited, 0, IsActive)!;
connected = false;
Assert(!delegates.MayReply(invited, revoked, 1, IsActive), "disconnected peer's invite is unusable");
delegates.RevokePeer(currentPeer);
connected = true;
Assert(!delegates.MayReply(invited, revoked, 1, IsActive), "reconnect does not restore old grants");
for (int i = 0; i < 8; i++) Assert(delegates.Issue(currentPeer, invited, 100, IsActive) is not null, "member invite budget " + (i + 1));
Assert(delegates.Issue(currentPeer, invited, 100, IsActive) is null, "per-member ticket quota");
delegates.Clear();
Assert(!delegates.CanAccept(invited, 100, IsActive), "closing the room invalidates all outstanding grants");

// Steam friends' room marker is an epoch, not a credential or a reusable invitation.
string epoch = new string('a', 32), discoveryNonce = new string('b', 32), staleEpoch = new string('c', 32);
string discoveryRequest = EasyTierDiscoveryWire.BuildRequest(epoch, discoveryNonce);
Assert(EasyTierDiscoveryWire.TryReadRequest(discoveryRequest, out var wireEpoch, out var wireNonce)
       && wireEpoch == epoch && wireNonce == discoveryNonce && discoveryRequest.Length < EasyTierInviteWire.MaxPacket,
       "discovery request carries the selected epoch and client correlation only");
Assert(!EasyTierDiscoveryWire.TryReadRequest(discoveryRequest + " ", out _, out _)
       && !EasyTierDiscoveryWire.TryReadRequest(discoveryRequest[..^1], out _, out _)
       && !EasyTierDiscoveryWire.TryReadRequest(discoveryRequest.Replace(discoveryNonce, epoch), out _, out _)
       && !EasyTierDiscoveryWire.TryReadRequest(EasyTierInviteWire.RequestPrefix + key, out _, out _),
       "malformed and mixed-protocol discovery requests rejected");
Assert(EasyTierDiscoveryWire.MayReceiveRequest(true, true, epoch)
       && EasyTierDiscoveryWire.MayShareRoom(true, true, epoch, epoch),
       "authenticated immediate friend can request a live room without visible game activity");
Assert(!EasyTierDiscoveryWire.MayReceiveRequest(false, true, epoch)
       && !EasyTierDiscoveryWire.MayReceiveRequest(true, false, epoch)
       && !EasyTierDiscoveryWire.MayReceiveRequest(true, true, "invalid")
       && !EasyTierDiscoveryWire.MayShareRoom(true, true, epoch, staleEpoch),
       "transport requires a live advertised room and friendship; credentials additionally require the exact marker");
Assert(!EasyTierDiscoveryWire.MayShareRoom(true, false, epoch, epoch), "public marker alone authorizes nobody");
Assert(!EasyTierDiscoveryWire.MayShareRoom(false, true, epoch, epoch)
       && !EasyTierDiscoveryWire.MayShareRoom(true, true, null, epoch), "closed, full or starting room cannot advertise credentials");
Assert(!EasyTierDiscoveryWire.MayShareRoom(true, true, staleEpoch, epoch), "same host's recreated lobby rejects a stale selection");

string roomCodeFixture = "sts2et1.sts2-" + new string('d', 24) + "." + new string('e', 48);
string discoveryReply = EasyTierDiscoveryWire.ReplyPrefix + discoveryNonce + " " + roomCodeFixture;
Assert(EasyTierDiscoveryWire.TryReadReply(discoveryReply, true, true, host, host, discoveryNonce, 10, 100, out string received)
       && received == roomCodeFixture && discoveryReply.Length <= EasyTierInviteWire.MaxPacket,
       "matching host returns credential only over bounded private reply");
Assert(!discoveryReply.StartsWith(EasyTierInviteWire.ReplyPrefix)
       && !discoveryRequest.Contains(roomCodeFixture) && !epoch.Contains(roomCodeFixture),
       "invites remain separate and discovery never publishes the credential");
Assert(!EasyTierDiscoveryWire.TryReadReply(discoveryReply, true, true, host, invited, discoveryNonce, 10, 100, out _)
       && !EasyTierDiscoveryWire.TryReadReply(discoveryReply, true, true, host, host, staleEpoch, 10, 100, out _),
       "spoofed host and wrong-nonce replies cannot join");
Assert(!EasyTierDiscoveryWire.TryReadReply(discoveryReply, false, true, host, host, discoveryNonce, 10, 100, out _)
       && !EasyTierDiscoveryWire.TryReadReply(discoveryReply, true, false, host, host, discoveryNonce, 10, 100, out _)
       && !EasyTierDiscoveryWire.TryReadReply(discoveryReply, true, true, host, host, discoveryNonce, 100, 100, out _)
       && !EasyTierDiscoveryWire.TryReadReply(discoveryReply + " ", true, true, host, host, discoveryNonce, 10, 100, out _),
       "screen exit, friendship change, expiration and malformed size prevent autojoin");

{
    const ulong a = 76561198012345001, b = 76561198012345002, c = 76561198012345003;
    const string memberMarker = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", nonce = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    var gate = new EasyTierDelegatedInvites();
    bool InLobby(ulong p) => p == b;
    string packet = EasyTierMemberDiscoveryWire.Request(memberMarker, nonce);
    Assert(EasyTierMemberDiscoveryWire.TryReadRequest(packet, out var shown, out var requested)
        && shown == memberMarker && requested == nonce
        && !EasyTierMemberDiscoveryWire.TryReadRequest(packet + " extra", out _, out _),
        "C selects B using an opaque member marker and independent nonce");
    string issued = gate.Issue(b, c, 0, InLobby)!;
    string answer = EasyTierMemberDiscoveryWire.Reply(nonce, a, issued);
    Assert(EasyTierMemberDiscoveryWire.TryReadReply(answer, nonce, b, b, c, out var target, out var claim)
        && target == a && claim == issued && answer.Length < EasyTierInviteWire.MaxPacket
        && !answer.Contains(roomCodeFixture), "B returns A's one-recipient ticket, not the room code");
    Assert(!EasyTierMemberDiscoveryWire.TryReadReply(answer, nonce, b, a, c, out _, out _)
        && !EasyTierMemberDiscoveryWire.TryReadReply(answer, memberMarker, b, b, c, out _, out _)
        && !EasyTierMemberDiscoveryWire.TryReadReply(EasyTierMemberDiscoveryWire.Reply(nonce, c, issued), nonce, b, b, c, out _, out _),
        "wrong sender, stale request, and destination that loops to C are rejected");
    Assert(!gate.MayReply(a, issued, 10, InLobby) && gate.MayReply(c, issued, 10, InLobby),
        "only C's authenticated Steam identity can redeem B's ticket with A");
    gate.RevokePeer(b);
    Assert(!gate.MayReply(c, issued, 11, InLobby), "B leaving revokes the pending join");
}


string resumeMarker = EasyTierInviteWire.CreateTicket(), resumeEpoch = EasyTierInviteWire.CreateTicket();
string resumeNonce = EasyTierInviteWire.CreateTicket();
Assert(EasyTierResumeDiscovery.Visible(true, resumeMarker, resumeEpoch, false),
    "a Steam host friend's open resume appears with no locally saved code");
Assert(!EasyTierResumeDiscovery.Visible(true, resumeMarker, null, false)
    && EasyTierResumeDiscovery.Visible(true, resumeMarker, null, true)
    && !EasyTierResumeDiscovery.Visible(false, resumeMarker, resumeEpoch, false)
    && !EasyTierResumeDiscovery.Visible(true, "", resumeEpoch, false),
    "old cached behavior stays, closed and non-friend resumes stay hidden");
string resumeAsk = EasyTierResumeDiscovery.Request(resumeEpoch, resumeNonce, invited);
Assert(EasyTierResumeDiscovery.TryRead(resumeAsk, out var parsedResumeEpoch, out var nonce42, out ulong seat42)
    && parsedResumeEpoch == resumeEpoch && nonce42 == resumeNonce && seat42 == invited, "request carries exact lobby token, nonce and claimed old seat");
Assert(!EasyTierResumeDiscovery.TryRead(resumeAsk + " extra", out _, out _, out _)
    && !EasyTierResumeDiscovery.TryRead(EasyTierResumeDiscovery.Request(resumeEpoch, resumeNonce, 1), out _, out _, out _)
    && !EasyTierResumeDiscovery.TryRead(EasyTierResumeDiscovery.Request("bad", resumeNonce, invited), out _, out _, out _),
    "malformed request and reserved host seat rejected");
Assert(!EasyTierResumeDiscovery.CanGrant(true, true, true, false, invited, invited, resumeEpoch, resumeEpoch)
    && !EasyTierResumeDiscovery.CanGrant(true, false, true, true, invited, invited, resumeEpoch, resumeEpoch)
    && !EasyTierResumeDiscovery.CanGrant(true, true, false, true, invited, invited, resumeEpoch, resumeEpoch)
    && !EasyTierResumeDiscovery.CanGrant(false, true, true, true, invited, invited, resumeEpoch, resumeEpoch)
    && !EasyTierResumeDiscovery.CanGrant(true, true, true, true, invited, host, resumeEpoch, resumeEpoch)
    && !EasyTierResumeDiscovery.CanGrant(true, true, true, true, invited, invited, wrong, resumeEpoch),
    "no secret to unapproved, closed, non-friend, changed lobby, wrong recipient or non-roster seat");
Assert(EasyTierResumeDiscovery.CanGrant(true, true, true, true, invited, invited, resumeEpoch, resumeEpoch)
    && EasyTierResumeDiscovery.Grant.Length + 32 + 1 + 20 + 1 + 86 <= EasyTierInviteWire.MaxPacket,
    "only explicitly approved original-seat friend gets a private bounded reply");

Assert(EasyTierResumeDiscovery.TryRead(EasyTierResumeDiscovery.Request(resumeEpoch, resumeNonce, 0), out _, out _, out var noConfig)
    && noConfig == 0, "new computer can request a seat with no local identity and no old config");
string fixtureCode = "sts2et1.sts2-" + new string('a', 24) + "." + new string('b', 48);
string seatReply = EasyTierResumeDiscovery.Reply(resumeNonce, ulong.MaxValue, fixtureCode);
Assert(EasyTierResumeDiscovery.TryReadReply(seatReply, resumeNonce, out var originalSeat, out var parsedCode)
    && originalSeat == ulong.MaxValue && parsedCode == fixtureCode,
    "approved persistent seat travels privately with the full code and exact nonce");
Assert(!EasyTierResumeDiscovery.TryReadReply(seatReply, wrong, out _, out _)
    && !EasyTierResumeDiscovery.TryReadReply(EasyTierResumeDiscovery.Reply(resumeNonce, 1, fixtureCode), resumeNonce, out _, out _)
    && !EasyTierResumeDiscovery.TryReadReply(seatReply + "x", resumeNonce, out _, out _),
    "wrong nonce, host seat, and oversized credentials cannot select a native seat");
foreach (int n in new[] { 5, 12, 192 })
{
    string longCode = "sts2et6" + fixtureCode[7..] + "." +
        string.Join(".", Enumerable.Range(1, n).Select(i => i.ToString("x16")));
    string hostReply = EasyTierInviteWire.ReplyPrefix + resumeNonce + " " + longCode;
    Assert(hostReply.Length <= EasyTierInviteWire.MaxPacket &&
        EasyTierInviteWire.TryReadHostRoom(hostReply, resumeNonce, out string invitedRoom) && invitedRoom == longCode,
        $"invites round trip {n} relays");
    Assert(EasyTierResumeDiscovery.TryReadReply(EasyTierResumeDiscovery.Reply(resumeNonce, ulong.MaxValue, longCode),
        resumeNonce, out _, out string resumedRoom) && resumedRoom == longCode, $"resume reply round trips {n} relays");
    Assert(!EasyTierInviteWire.ValidRoomCode(longCode + ".0000000000000001"), "duplicate relay keys rejected");
}
Assert(!EasyTierInviteWire.ValidRoomCode("sts2et6" + fixtureCode[7..] + ".0000000000000001"), "short malformed v6 code rejected");
string storePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sts2-seat-test-" + Guid.NewGuid().ToString("N"));
try
{
    var firstStore = new EasyTierResumeSeats(storePath);
    string oldRun = "hostA:profile0:runA", nextRun = "hostA:profile0:runB", otherHost = "hostB:profile0:runA";
    Assert(firstStore.Find(oldRun, invited) == null, "unbound Steam account cannot claim an old seat on its own");
    Assert(firstStore.TryBind(oldRun, invited, ulong.MaxValue), "explicit host decision persists a one-to-one old-seat binding");
    var restartedHost = new EasyTierResumeSeats(storePath);
    Assert(restartedHost.Find(oldRun, invited) == ulong.MaxValue && restartedHost.Find(oldRun, uninvited) == null,
        "new guest device using the same Steam account recovers the old seat after host restart with no guest config");
    Assert(!restartedHost.TryBind(oldRun, uninvited, ulong.MaxValue) && !restartedHost.TryBind(oldRun, invited, 2)
        && !restartedHost.TryBind(oldRun, invited, 1),
        "no stealing an assigned seat, switching an existing binding, or assigning the host");
    Assert(restartedHost.Find(nextRun, invited) == null && restartedHost.Find(otherHost, invited) == null
        && restartedHost.TryBind(nextRun, uninvited, ulong.MaxValue),
        "bindings are scoped to the original run and host account");
    var path = System.IO.Path.Combine(storePath, "resume-seats-v1.json");
    System.IO.File.WriteAllText(path, "{}");
    bool closed = false;
    try { new EasyTierResumeSeats(storePath).Find(oldRun, invited); }
    catch (System.Text.Json.JsonException) { closed = true; }
    Assert(closed, "corrupt binding store fails closed rather than reassigning a seat");
}
finally { if (System.IO.Directory.Exists(storePath)) System.IO.Directory.Delete(storePath, true); }


{
 string nonce=new('1',32);
 string[] keys=["0123456789abcdef","1023456789abcdef","2023456789abcdef","3023456789abcdef"];
 for(int i=0;i<=4;i++)
 {
  int v=Math.Min(i+1,4);
  string code=$"sts2et{v}.sts2-"+new string('a',24)+"."+new string('b',48)+
    (i==0?"":"."+string.Join(".",keys.Take(i)));
  Assert(EasyTierInviteWire.TryReadHostRoom(EasyTierInviteWire.ReplyPrefix+nonce+" "+code,nonce,out var actual)
    && actual==code, "host and delegated room reply carries v"+v+" with "+i+" relay fingerprints");
  Assert(EasyTierDiscoveryWire.TryReadReply(EasyTierDiscoveryWire.ReplyPrefix+nonce+" "+code,true,true,123,123,nonce,1,2,out actual)
    && actual==code, "friend discovery preserves full room code");
  string reply=EasyTierResumeDiscovery.Reply(nonce,ulong.MaxValue,code);
  Assert(reply.Length<=EasyTierInviteWire.MaxPacket && EasyTierResumeDiscovery.TryReadReply(reply,nonce,out var seat,out actual)
    && seat==ulong.MaxValue && actual==code,"resume seat packet stays within bounded transport limit");
  if(i>0) Assert(!EasyTierInviteWire.ValidRoomCode(code.AsSpan(0,code.Length-1)),"truncated relay fingerprint rejected");
  if(i==4) Assert(!EasyTierInviteWire.ValidRoomCode(code.Replace(keys[3],keys[0])),"duplicate relay fingerprint rejected");
 }
}
