import struct, select, threading, os, pathlib, secrets, signal, socket, subprocess, sys, tempfile, time
base=pathlib.Path.cwd()
godot,core,game,resource,mod_resource=sys.argv[1:6]
d=pathlib.Path(tempfile.mkdtemp(prefix="run-",dir=base))
print("RUN="+str(d),flush=True)
with socket.socket() as s:
 s.bind(("127.0.0.1",0)); relay_port=s.getsockname()[1]
with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as s: s.bind(("127.0.0.1",33771))
scheme=os.environ.get("FIX_SCHEME","tcp")
external=os.environ.get("FIX_EXTERNAL")
relay=external or f"{scheme}://127.0.0.1:{relay_port}"
fault=os.environ.get("FIX_FAULT")
bond=os.environ.get("FIX_BOND")
backup=None
if bond:
 assert not external and not fault and scheme=="tcp"
 with socket.socket() as s:
  s.bind(("127.0.0.1",0)); backup_port=s.getsockname()[1]
 backup=f"tcp://127.0.0.1:{backup_port}"
extras=[]
wide_count=8 if bond=="auto" else 12 if bond in ("all", "last-only") else 4 if bond=="four" else 2
if bond in ("four", "all", "last-only", "auto"):
 for i in range(wide_count-2):
  with socket.socket() as s:
   s.bind(("127.0.0.1",0)); port_extra=s.getsockname()[1]
  extras.append(f"tcp://127.0.0.1:{port_extra}")
drop=threading.Event()
proxy=None
slow_relay = bond == "managed-direct" and os.environ.get("FIX_ONE_NODE") == "1"
delayed=int(os.environ.get("FIX_DELAY_MS","0"))
if delayed:
 assert not external and not bond and not fault and 0<delayed<=150
 print("FAULT first local relay connection delayed downstream",delayed,"ms per read",flush=True)
if delayed or slow_relay or fault == "silent" or bond in ("asymmetric","asymmetric-up","latency"):
 assert not external and scheme=="tcp"
 proxy=socket.socket()
 proxy.bind(("127.0.0.1",relay_port)); proxy.listen()
 with socket.socket() as s:
  s.bind(("127.0.0.1",0)); backend=s.getsockname()[1]
 def forward(a,b,delay):
  try:
   with a,b:
    while True:
     available,_,_=select.select([a,b],[],[],1)
     for src in available:
      chunk=src.recv(32768)
      if not chunk: return
      if not drop.is_set() or bond=="asymmetric" and src==a or bond=="asymmetric-up" and src==b:
       if delay and src==b: time.sleep(delay)
       (b if src==a else a).sendall(chunk)
  except OSError: pass
 def accept():
  connections=0
  try:
   while True:
    a,_=proxy.accept()
    try: b=socket.create_connection(("127.0.0.1",backend),1)
    except OSError: a.close(); continue
    connections+=1
    delay=delayed/1000 if delayed and connections==1 else .05 if slow_relay and connections==1 else .10 if bond=="latency" and connections==1 else 0
    threading.Thread(target=forward,args=(a,b,delay),daemon=True).start()
  except OSError: pass
 threading.Thread(target=accept,daemon=True).start()
direct_mode=os.environ.get("FIX_DIRECT_CUT","both")
direct_drop=threading.Event()
direct_env={}
if bond=="direct":
 assert not external and direct_mode in ("both","host","guest")
 loop="127.0.0.1"
 def bind_udp():
  s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM);s.bind((loop,0));return s
 with bind_udp() as h,bind_udp() as g:
  host_addr=h.getsockname();guest_addr=g.getsockname()
 hface=bind_udp();gface=bind_udp()
 direct_env=dict(FIX_DIRECT_HOST=str(host_addr[1]),FIX_DIRECT_GUEST=str(guest_addr[1]),
    FIX_DIRECT_HOST_FACE=str(hface.getsockname()[1]),FIX_DIRECT_GUEST_FACE=str(gface.getsockname()[1]))
 def direct_bridge(face,out,src_addr,dst_addr,role):
  while True:
   try:
    data,origin=face.recvfrom(2048)
    if origin==src_addr and not (direct_drop.is_set() and direct_mode in ("both",role)):
     out.sendto(data,dst_addr)
   except OSError:return
 map_mode=os.environ.get("FIX_MAPPING","normal")
 assert map_mode in ("normal","invalid-first","offline","mismatch")
 stun=bind_udp();wrong_source=bind_udp();unused_candidate=bind_udp()
 direct_env["FIX_STUN_PORT"]=str(stun.getsockname()[1])
 peer_maps={host_addr:gface.getsockname()[1],guest_addr:hface.getsockname()[1]}
 if map_mode=="mismatch":peer_maps[guest_addr]=unused_candidate.getsockname()[1]
 observed=set()
 def answer(id,port):
  cookie=0x2112a442
  addr=0x7f000001^cookie
  return struct.pack("!HHI",0x0101,12,cookie)+id+struct.pack("!HHBBHI",0x20,8,0,1,port^(cookie>>16),addr)
 def mapping():
  while True:
   try:
    req,source=stun.recvfrom(512)
    if source not in peer_maps or len(req)!=20 or req[:8]!=bytes.fromhex("000100002112a442"):continue
    observed.add(source)
    if map_mode=="offline":continue
    tx=req[8:]
    if map_mode=="invalid-first":
     wrong_source.sendto(answer(tx,unused_candidate.getsockname()[1]),source)
     stun.sendto(answer(bytes([tx[0]^1])+tx[1:],unused_candidate.getsockname()[1]),source)
     time.sleep(.06)
    stun.sendto(answer(tx,peer_maps[source]),source)
   except OSError:return
 threading.Thread(target=mapping,daemon=True).start()
 for args in [(hface,gface,host_addr,guest_addr,"host"),(gface,hface,guest_addr,host_addr,"guest")]:
  threading.Thread(target=direct_bridge,args=args,daemon=True).start()
if bond=="managed-direct":
 direct_drop=threading.Event()
 direct_env={}
 import threading
 def bind_udp_auto():
  s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM);s.bind(("127.0.0.1",0));return s
 faces={role:bind_udp_auto() for role in ("host","guest")}
 mode=os.environ.get("FIX_MAPPING","normal")
 dead={role:bind_udp_auto() for role in faces}
 stuns={(role,i):bind_udp_auto() for role in faces for i in (0,1)}
 seen={}
 for (role,i),stun in stuns.items(): direct_env["AUTO_STUN_"+role.upper()+("_ALT" if i else "")]=str(stun.getsockname()[1])
 def mapping_auto(role,i):
  other="guest" if role=="host" else "host"
  while True:
   req,source=stuns[(role,i)].recvfrom(512)
   if len(req)!=20 or req[:8]!=bytes.fromhex("000100002112a442"):continue
   if role in seen and seen[role]!=source:continue
   seen[role]=source
   if mode in ("offline","ipv6") or mode=="stun-failover" and i==0:continue
   cookie=0x2112a442; port=(dead if mode=="alternate" and i==0 else faces)[other].getsockname()[1]
   answer=struct.pack("!HHI",0x0101,12,cookie)+req[8:]+struct.pack("!HHBBHI",0x20,8,0,1,port^(cookie>>16),0x7f000001^cookie)
   stuns[(role,i)].sendto(answer,source)
 def pump_auto(role):
  other="guest" if role=="host" else "host"
  while True:
   msg,src=faces[role].recvfrom(2048)
   if not direct_drop.is_set() and seen.get(role)==src and other in seen:
    if mode=="slow-direct": time.sleep(.06)
    faces[other].sendto(msg,seen[other])
 for role in faces:
  for i in (0,1): threading.Thread(target=mapping_auto,args=(role,i),daemon=True).start()
  threading.Thread(target=pump_auto,args=(role,),daemon=True).start()
 if mode=="ipv6":
  def bind_v6():
   sk6=socket.socket(socket.AF_INET6,socket.SOCK_DGRAM)
   sk6.bind(("::1",0)); return sk6
  faces6={role:bind_v6() for role in faces}
  stuns6={role:bind_v6() for role in faces}
  sources6={}
  for role,stun in stuns6.items(): direct_env["AUTO_STUN_"+role.upper()+"_V6"]=str(stun.getsockname()[1])
  def mapping6(role):
   other="guest" if role=="host" else "host"
   while True:
    req,source=stuns6[role].recvfrom(512)
    if len(req)!=20 or req[:8]!=bytes.fromhex("000100002112a442"):continue
    sources6[role]=source
    if role not in seen or source[1]!=seen[role][1]:continue
    mask=req[4:]
    enc=bytes(a^b for a,b in zip(socket.inet_pton(socket.AF_INET6,"::1"),mask))
    cookie=0x2112a442; port=faces6[other].getsockname()[1]
    answer=struct.pack("!HHI",0x0101,24,cookie)+req[8:]+struct.pack("!HHBBH",0x20,20,0,2,port^(cookie>>16))+enc
    stuns6[role].sendto(answer,source)
  def pump6(role):
   other="guest" if role=="host" else "host"
   while True:
    msg,src=faces6[role].recvfrom(2048)
    if not direct_drop.is_set() and sources6.get(role)==src and other in sources6:
     faces6[other].sendto(msg,sources6[other])
  for role in faces:
   threading.Thread(target=mapping6,args=(role,),daemon=True).start()
   threading.Thread(target=pump6,args=(role,),daemon=True).start()
many=os.environ.get("FIX_MANY")=="1"
players=int(os.environ.get("FIX_PLAYERS","6"))
assert players in (6,8,12,16)
with socket.socket() as down:
 down.bind(("127.0.0.1",0)); down_port=down.getsockname()[1]
unavailable=f"tcp://127.0.0.1:{down_port}"
secret=secrets.token_hex(24)
room="sts2et1.sts2-"+secrets.token_hex(12)+"."+secret
env=dict(os.environ, **direct_env, QUALITY_GAME=game, QUALITY_GAME_PCK=resource, QUALITY_MOD_PCK=mod_resource,
        QUALITY_MOD=os.environ.get("FIX_DLL_PATH",str(base/"dll/sts2_lan_connect.dll")), FIX_SYNC=str(d),FIX_RELAY=relay,FIX_ROOM=room)
procs=[]
def start(role,cmd,index=0):
 cold=role.endswith("-cold")
 profile=role.removesuffix("-cold")
 home=d/(profile+"-profile");home.mkdir(exist_ok=cold)
 relays=(f"{relay} {backup}" if bond!="backup-only" or role=="host" else backup) if backup else relay
 if bond=="primary-only" and role=="guest" or os.environ.get("FIX_ONE_NODE")=="1": relays=relay
 if extras: relays+=" "+" ".join(extras)
 if bond=="last-only" and role!="host": relays=extras[-1]
 if cold: relays=extras[-1] if extras else backup or relay
 env1=dict(env,FIX_INDEX=str(index),FIX_PHASE="cold" if cold else "initial",FIX_RELAYS=relays,FIX_ROLE="guest" if role.startswith("guest") else profile,XDG_DATA_HOME=str(home),XDG_CONFIG_HOME=str(home),XDG_CACHE_HOME=str(home))
 with (d/(role+".log")).open("w") as log:
  p=subprocess.Popen(cmd,env=env1,stdin=subprocess.DEVNULL,stdout=log,stderr=subprocess.STDOUT)
 procs.append((role,p))
 return p
try:
 if not external:
  relay_args=[core,"--no-tun","--disable-upnp","true","--listeners",
              f"tcp://127.0.0.1:{backend}" if proxy else relay,"--network-name","local-isolated-relay","--rpc-portal","0","--stun-servers","--stun-servers-v6"]
  r=start("relay",relay_args)
  if backup:
   backup_args=relay_args.copy(); backup_args[backup_args.index("--listeners")+1]=backup
   backup_args[backup_args.index("--network-name")+1]="second-isolated-relay"
  def start_backups():
   rb=start("relay-backup",backup_args)
   extra_processes=[]
   for index,endpoint in enumerate(extras):
    extra_args=relay_args.copy()
    extra_args[extra_args.index("--listeners")+1]=endpoint
    extra_args[extra_args.index("--network-name")+1]="extra-isolated-relay-"+str(index)
    extra_processes.append(start("relay-extra-"+str(index),extra_args))
   return rb,extra_processes
  # Establish lane zero before adding the relays that should survive the cut.
  rb,extra_processes=(None,[]) if not backup or bond in ("both","all","four") and not many else start_backups()
  time.sleep(.4)
  if r.poll() is not None: raise RuntimeError("relay failed")
 cmd=[godot,"--headless","--path",str(base/"probe")]
 h=start("host",cmd)
 peers=[start("guest-"+str(i) if many else "guest",cmd,index=i) for i in range(players-1 if many else 1)]
 if os.environ.get("FIX_OBSERVER")=="1":
  assert bond=="direct" and not many
  peers.append(start("observer",cmd,index=1))
 end=time.monotonic()+(200 + int(os.environ.get("FIX_SOAK","0"))*1.3 if many else 100)
 injected=False
 cascade=os.environ.get("FIX_CASCADE")=="1"
 step=0
 if cascade: assert many and bond=="four" and not external
 while time.monotonic()<end:
  if cascade and step<6 and (d/("round-"+str((step+1)*30))).exists():
   if step==0: r.terminate();r.wait(3)
   elif step==1: rb.terminate();rb.wait(3)
   elif step==2: extra_processes[0].terminate();extra_processes[0].wait(3)
   elif step==3: r=start("relay-restored",relay_args)
   elif step==4: extra_processes[1].terminate();extra_processes[1].wait(3)
   else: rb=start("relay-backup-restored",backup_args)
   print("FAULT cascade",step,["close 0","close 1","close 2","restore 0","close 3","restore 1"][step],flush=True)
   step+=1
  if any(p.poll() not in (None,0) for p in [h,*peers]): break
  if all(p.poll()==0 for p in [h,*peers]): break
  if bond in ("both","all","four") and not many and rb is None and (d/"joined").exists():
   rb,extra_processes=start_backups()
  if bond=="direct" and not injected and (d/"host-direct-msg").exists() and (d/"guest-direct-msg").exists():
   injected=True
   print("FAULT direct UDP only: "+direct_mode,flush=True)
   direct_drop.set();(d/"direct-cut").touch()
  if bond=="direct" and injected and not (d/"direct-restored").exists() and (d/"host-direct-fallback-msg").exists() and (d/"guest-direct-fallback-msg").exists():
   direct_drop.clear();(d/"direct-restored").touch()
  if bond and not injected and (d/"host-bond-precut").exists() and (d/"guest-bond-precut").exists():
   injected=True
   if bond in ("asymmetric","asymmetric-up"):
    print("FAULT primary relay one-way blackhole: "+bond,flush=True)
    drop.set()
   else:
    print("FAULT primary relay removed permanently",flush=True)
    r.terminate(); r.wait(3)
    if bond in ("four", "all"):
     rb.terminate();rb.wait(3)
     print("FAULT second relay removed permanently too",flush=True)
    if bond=="all":
     for old in extra_processes[:-1]: old.terminate()
     for old in extra_processes[:-1]: old.wait(3)
     print("FAULT all but relay lane 11 removed",flush=True)
   (d/"bond-cut").touch()
  if bond=="steam-backup" and not injected and (d/"steam-precut-host").exists() and (d/"steam-precut-guest").exists():
   injected=True
   for proc in (r,rb):
    proc.terminate();proc.wait(3)
   print("FAULT all EasyTier relays permanently removed; simulated Steam stays up",flush=True)
   (d/"steam-relays-off").touch()
  if bond=="managed-direct" and not injected and (d/"auto-host-ready").exists() and (d/"auto-guest-ready").exists():
   injected=True; direct_drop.set(); (d/"auto-cut").touch()
   cut_at=time.monotonic()
  if bond=="managed-direct" and injected and os.environ.get("FIX_RETRY")=="1" and direct_drop.is_set() and time.monotonic()-cut_at>10:
   # Require fresh discovery. The previous mapped tuples cannot carry data.
   seen.clear()
   direct_drop.clear()
   (d/"auto-restored").touch()
  if fault and not injected and (d/"joined").exists():
   injected=True
   if fault=="silent":
    print("FAULT blackhole 8s, sockets remain open",flush=True)
    drop.set(); time.sleep(8); drop.clear()
   elif fault=="restart":
    print("FAULT stop and restart stock relay",flush=True)
    r.terminate();r.wait(3);time.sleep(1.5)
    r=start("relay-restarted",relay_args)
   else: raise ValueError(fault)
   (d/"link-restored").touch()
  time.sleep(.2)
 if bond=="direct":
  print("DISCOVERY source tuples accepted by owned fixture:",len(observed),flush=True)
  consent=os.environ.get("FIX_CONSENT","both")
  expected=0 if consent!="both" else (1 if map_mode=="offline" else 2)
  assert len(observed)==expected
 if bond=="managed-direct":
  print("STUN_ROLE_COUNT",len(seen),flush=True)
  if mode=="ipv6":
   print("V6_STUN_ROLE_COUNT",len(sources6),flush=True)
   assert len(sources6)==2
 print("EXIT",*(p.poll() for p in [h,*peers]),flush=True)
 assert all(p.poll()==0 for p in [h,*peers])
 if os.environ.get("FIX_COLD")=="1":
  assert not many
  h2=start("host-cold",cmd)
  g2=start("guest-cold",cmd)
  end=time.monotonic()+45
  while time.monotonic()<end and all(p.poll() in (None,0) for p in [h2,g2]) and not all(p.poll()==0 for p in [h2,g2]):
   time.sleep(.15)
  print("COLD EXIT",h2.poll(),g2.poll(),flush=True)
  assert h2.poll()==g2.poll()==0

finally:
 for role,p in reversed(procs):
  if p.poll() is None: p.send_signal(signal.SIGTERM)
  try:p.wait(2)
  except subprocess.TimeoutExpired:p.kill();p.wait()
 send_errors=0
 for role,p in procs:
  path=d/(role+".log")
  for line in path.read_text(errors="replace").splitlines():
   if line.startswith("ERROR: Unable to send packet on channel"):
    send_errors+=1
   if line.startswith(("PASS","ERROR","JOIN_RESULT","   at:","  at ")) or "Exception" in line or role=="relay" and "error:" in line:
    print(role, line.replace(room,"[room]").replace(secret,"[secret]"),flush=True)

# An ENet error need not change the Godot process exit code.
if send_errors:
 raise RuntimeError(f"ENet host send errors: {send_errors}")
print("PASS no ENet send errors",flush=True)
