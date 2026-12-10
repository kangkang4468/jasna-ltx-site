Jasna-LTX 本地一键启动（Win11 免开发环境）
==========================================

这个目录里的启动器不依赖 Python、Node、npm 或管理员权限，只需要 Win11 自带的 .NET Framework（系统自带）。

使用方法
--------
1. 把整个 jasna-ltx-site 文件夹复制到你的 Win11 电脑上（保持目录结构，不要只复制 local-launcher）。
2. 双击 local-launcher 里的「启动本地站.bat」。
3. 会自动打开默认浏览器，地址类似 http://127.0.0.1:随机端口/ ，里面就是完整的资源站，封面也是本地的。
4. 屏幕上会有一个黑色控制台窗口，显示实际访问地址；关闭这个窗口就等于停止服务。
5. 也可以双击「停止本地站.bat」强制结束服务。

端口说明
--------
默认使用系统自动分配的空闲端口（每次可能不同），黑窗口里会打印真实地址。
如果希望固定端口，可以不用 bat，手动运行：

  JasnaLocalServer.exe "网站根目录绝对路径" -port 8080

例如：

  JasnaLocalServer.exe "E:\个人源码\jasna-ltx-site" -port 8080

然后浏览器访问 http://127.0.0.1:8080/

增量更新（手动按钮）
------------------
页面顶部「增量更新」按钮只在本地启动时出现，GitHub Pages 上会自动隐藏。
点一次会做这些事（不会覆盖你已有的收藏/已看标记，它们存在浏览器里）：
1. 只处理 Jasna-LTX 去马赛克番号：候选番号优先来自 Nyaa 的 LTX 种子（sukebei.nyaa.si，q=LTX），不足时再从 JavDB 列表页补充，一次最多补 20 部。
2. 每个候选番号都会校验去马赛克图 https://cf.javfree.me/HLIC/<番号>-demosaic.jpeg 是否存在（返回图片才收录，404 直接跳过，网络不可达计入 unreachable）；标题/封面/日期/评分仍从 JavDB 列表页提取，Nyaa 种子链接写入 link 字段。
3. 本地已有的番号只刷新有变动的标题/日期/评分/去马赛克图，不会重复添加；新封面下载到 covers/ 目录并转为本地 WebP。
4. 如果 Nyaa/JavDB/去马赛克图服务暂时连不上，会回退到 GitHub 同步结果，但只取 data/movies.json 里已经带 -demosaic.jpeg 去马赛克图的番号。
5. 写回本地 data/movies.json，页面自动刷新即可看到最新番号信息。整个过程不需要装 Python。

网络说明
--------
JavDB 主站 javdb.com 在部分网络下打不开；程序会自动依次尝试 javdb570.com / javdb581.com / javdb582.com 镜像。
如果你必须通过代理才能访问，可以不用 bat，手动带代理参数启动：

  JasnaLocalServer.exe -proxy http://127.0.0.1:7890 "E:\个人源码\jasna-ltx-site"

（普通双击启动不用管代理参数；端口仍可用 -port 指定。）

文件说明
--------
JasnaLocalServer.exe   编译好的本地静态服务器（无需安装任何运行环境；加 -no-browser 参数可不自动开浏览器）
JasnaLocalServer.cs    源代码，想改端口/逻辑可以用 Visual Studio 或 csc 重新编译
启动本地站.bat          双击启动
停止本地站.bat          双击停止
start-local.bat        英文别名，功能同上
stop-local.bat         英文别名，功能同上

注意事项
--------
- 只能在本机访问（127.0.0.1），不会暴露到局域网，也不需要防火墙放行。
- 数据文件是 data/movies.json，封面在 covers/；如果你更新了这些文件，刷新浏览器即可看到，不需要重启服务。
- 如果双击 bat 后浏览器没自动打开，看黑窗口里打印的地址，手动复制到浏览器即可。
- 如果提示端口被占用，换一个固定端口参数重试。
