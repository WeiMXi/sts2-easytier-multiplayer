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
Assert(EasyTierDiscoveryWire.MayShareRoom(true, true, epoch, epoch), "authenticated friend may redeem current open lobby");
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
