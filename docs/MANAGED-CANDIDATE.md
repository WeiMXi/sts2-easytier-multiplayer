# 0.2.0 纯 C# 联机候选

这是独立开发分支，不是 Steam 工坊或 GitHub Release。房主和成员需要同一构建；
不要和稳定版或早期 C# 候选混装。

- 游戏进程内直接运行托管 EasyTier 传输，不启动 EasyTier CLI 或 core。
- 保留现有公共中继；P2P 默认尝试，可以在节点设置关闭，下次建房或加入生效。
  双方启用、入房并核对现有游戏连接后才开始地址发现；对应队友可能看到来源 IP。
  IPv4 和 IPv6 候选都可尝试，直连失败继续走中继。新单节点房间支持 P2P；旧单节点码保留原路径。
- F9 直接读取内存中的 RTT、已确认路径、收发包数和帧字节数。
  面板标注已验证的 IPv4／IPv6 直连、路由通告和最近收包时间。UDP 映射是有限观察，不代表完整 NAT 分类。
- 可选的房间码加密存储默认关闭。口令不是入房条件，也不会加密游戏存档。

## 构建

使用仓库现有构建入口和 .NET 9／Godot Mono；向脚本传入安装了对应游戏构建的目录及
全新、空的输出目录。不要复用原生版的输出目录，也不要按旧版说明添入 EasyTier 文件。普通构建不包含回环测试环境的注入功能。不要把测试脚本、
游戏程序集或 EasyTier 可执行文件当作候选 Mod 内容一起分发。

## 回归夹具

见 `tests/ManagedNatFixture`。使用 `-p:EnableDirectLab=true` 构建测试版，
用 FIX_DLL_PATH 指向它，再向运行脚本传入 GODOT EASYTIER_CORE GAME_DATA GAME_PCK
MOD_PCK。只应在隔离回环环境用合成身份执行。EasyTier 可执行文件是夹具所需的
外部对照中继，不是 Mod 的构建产物或依赖。

- FIX_BOND=managed-direct：同套接字地址发现、直连数据、切断后回退到中继、F9 路径跟随。
- FIX_MAPPING=alternate，FIX_ONE_NODE=1：主候选不可达，改用第二个；新单节点房间。
- FIX_MAPPING=stun-failover：主地址发现点无响应。
- FIX_MAPPING=ipv6：IPv4 发现不响应时改走 IPv6 直连，断流后回中继。
- FIX_CONSENT=guest：房主禁用直连，双方不发送地址发现请求，继续通过中继联机。

分支基线是在 Linux 下用游戏 v0.115.0 程序集运行的隔离回归，不等同于公开发行。
