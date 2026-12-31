<div align="center">

  <img src="docs/images/xxb-icon.png" width="128" alt="XXB">
  <h1>XXB</h1>

  <p>面向《星布谷地》的 Windows 桌面辅助工具 · .NET 10 + WPF</p>

  <p>
    <a href="https://dotnet.microsoft.com/download/dotnet/10.0"><img alt="platform" src="https://img.shields.io/badge/platform-Windows-1E9BFA?logo=windows&style=flat-square"></a>
    <a href="https://gitcode.com/MYWENT/XXB/releases/latest"><img alt="release" src="https://img.shields.io/badge/release-GitCode-1E9BFA?style=flat-square"></a>
  </p>

</div>





## 功能介绍

1、自动钓鱼

<p align="center">
  <img src="docs/images/fishing-template.png" width="720" alt="钓鱼模板与步骤开关">
</p>

2、获取识别

<p align="center">
  <img src="docs/images/recognition-statistics.png" width="720" alt="获取识别统计页面">
</p>


3、自动砍树

<p align="center">
  <img src="docs/images/woodcutting-summary.png" width="720" alt="自动砍树停止汇总">
</p>

4、自动跳舞

<p align="center">
  <img src="docs/images/dance-result.png" width="720" alt="自动跳舞成绩">
</p>

<p align="center">
  <img src="docs/images/dance-sequence.png" width="720" alt="自动跳舞按键提示">
</p>

5、友邻日常

<p align="center">
  <img src="docs/images/friendly-daily.png" width="720" alt="友邻日常设置页面">
</p>


## XXB问题反馈

提[issue](https://github.com/mywen35-beep/XXB/issues)或群聊反馈（qq群：1138594963）

## 下载安装

软件提供[便携版zip](https://gitcode.com/MYWENT/XXB/releases)，解压后即可运行 XXB.exe。

## 使用教程

1、在运行页启动要运行的模块，然后切回游戏窗口即可。

2、自动钓鱼：①湖钓：需要用地面贴图在湖边画上白线，围成一个圈即可循环自动钓鱼。②海钓：走到海边启动钓鱼模块即可沿着海岸线自动寻路找鱼钓鱼，需要地图全开才可实现循环。③体力：需要先配置好食物，0体力时自动补充。④拉线：自动识别咬钩标志并拉线；支持海钓红线自动拉线；支持后台拉线。⑤获取识别：开启后自动ocr识别，识别区域支持调整。可以用来识别自动钓鱼时的获取与统计。

3、自动砍树：需按照使用说明步骤树场并启动，平均1分钟砍伐10棵树（已包含拾取时间）。

4、自动跳舞：浮窗会根据第一遍判断出按键时序，可辅助手动跳舞，同时也支持自动按键，全通S评价；需手动参与跳舞匹配，启动自动跳舞后等待阿莱指示即可。

5、友邻日常：自动闲聊（支持设置闲聊次数刷历程），自动送礼（初始需截图送的物品），自动友邻专属任务。

## 注意事项

1、仅支持16：9窗口.

2、部分功能需管理员权限运行才可使用，设置页提供管理员启动开关，建议首次运行打开开关.

3、yolo推理默认提供 CPU 和 DirectML 两种推理方式（a卡也支持）。CUDA/TensorRT 是可选后端，需要另行配置 NVIDIA 运行环境。


## 开发者

### 环境要求

- Windows x64
- .NET 10 SDK
- Visual Studio IDE：Visual Studio 2026 18.0 或更高版本；仅使用命令行构建时安装 .NET 10 SDK 即可。

首次构建需要联网还原 NuGet 依赖：

```powershell
dotnet restore XXB.slnx
dotnet build src/Desktop/Desktop.csproj --configuration Debug
```

运行单元测试：

```powershell
dotnet test tests/Tests/Tests.csproj --filter "TestCategory=Unit"
```

按测试名筛选，例如只运行钓鱼相关测试；界面、原生交互和 GPU 集成测试分别标记了类别，可按需筛选：

```powershell
dotnet test tests/Tests/Tests.csproj --filter "FullyQualifiedName~Fishing"
dotnet test tests/Tests/Tests.csproj --filter "TestCategory=UI"
```

从仓库根目录启动开发版：

```powershell
dotnet run --project src/Desktop/Desktop.csproj --configuration Debug -- --development
```


## 许可证与声明

本软件免费提供。项目自有源代码依据 GNU GPL-3.0-only 许可，完整条款见 [LICENSE](LICENSE)。

运行版包含第三方组件和 PP-OCRv6 模型资源。组件版本、许可标识及随应用分发的许可证文本见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)；构建和发布输出会一并包含这些文件。

本项目是独立的非官方游戏粉丝项目，与相关游戏的开发商及发行商无隶属关系，也未获其认可。游戏名称、商标、素材及第三方依赖不属于本项目代码许可范围，分别归其权利人所有并遵循各自许可。

本项目仅供技术学习与个人研究使用。使用前，请自行核对相关游戏的用户协议、平台规则及适用法律法规，并确认使用本软件符合相关规定。因使用本软件产生的风险（包括但不限于账号封禁）由使用者自行承担；作者不承担因此产生的赔偿或补偿责任，也不提供申诉协助。
