# HumanDuck · Human鸭

HumanDuck 是一款面向 3D 角色创作者的 Windows 桌面工具。把自己的 GLB 模型拖进窗口，就能查看角色的几何和基础色贴图。有兼容的 DNA 模板时，还可以拟合头部，调整人物的材质与造型。

**[下载 Windows x64 完整版（v0.1.0，281.4 MiB）](https://github.com/NongNongYaEr/HumanDuck/releases/download/v0.1.0/HumanDuck-0.1-clean-Lumen-win-x64.zip)** · [版本说明](https://github.com/NongNongYaEr/HumanDuck/releases/tag/v0.1.0)

## 第一次打开

1. 将下载的 ZIP 完整解压到一个文件夹。阅读并同意随包的 [Lumen 运行时许可](LUMEN-EULA.md) 后，双击 `HumanDuck.exe`。
2. 第一次打开时，人物库为空。把一个 `.glb` 文件拖进主窗口，或点击「导入 GLB」。再拖入一个模型即可切换预览。
3. 要拟合头部，在「导入与拟合」中选择自己的模型和兼容的 DNA 模板。已有的 `.hduckchar` 人物包可以从「预设」导入。

人物和皮肤套装保存在 `%LOCALAPPDATA%\HumanDuck-Clean\Characters`。角色模型、皮肤、毛发和服装由创作者自行导入。

## 预览环境

完整版内置 Unreal Engine 5.8 Lumen、.NET 8 桌面运行时和 VC++ 运行库。硬件 Lumen 需要支持 DirectX 12、Shader Model 6 和硬件光线追踪的显卡及驱动。当前 GLB 基础色贴图按顶点 UV 采样，低密度网格上的贴图细节可能较少。

## 从源码构建

安装 PowerShell 7、.NET 8 SDK（或能面向 .NET 8 编译的更新 SDK 及本机目标包）、Visual Studio 2022 C++ x64 生成工具和 Windows SDK。在源码目录中运行：

```powershell
pwsh -File .\build.ps1
.\.build\app\HumanDuck.exe
```

默认构建包含 WinForms 桌面程序、Direct3D 12 视口和 DNA 桥接库。所用 C++ 依赖的源码已随附。桌面构建只使用本机的 .NET 目标包和工具链。使用 Python 3.10 或更新版本可执行渲染回归，测试会在本地临时生成几何体。

```powershell
python tests/verify.py --mode gpu
```

## 构建内置 Lumen 的完整版

安装 UE 5.8 和对应的 Windows 构建工具，先运行上面的桌面构建，再在源码目录运行以下命令。将 `$enginePath` 设为引擎安装目录，将 `$crtPath` 设为 Visual Studio 的 `VC/Redist/MSVC/<版本>/x64/Microsoft.VC143.CRT` 目录。

```powershell
.\Cook-HumanDuckScene.ps1 -EngineRoot $enginePath
.\Build-HumanDuckEmbeddedRuntime.ps1 -CookDirectory .build/scene-cook/Saved/Cooked/Windows -EngineRoot $enginePath -OutputDirectory .build/scene-runtime
python tools/package_lumen.py --stage .build/scene-runtime --engine-root "$enginePath" --vc-redist "$crtPath"
```

烹制脚本使用引擎的空场景和项目的两种通用材质。内嵌运行时采用 UE 的 Shipping 配置。打包脚本按 UE 的暂存清单收录文件，并从本机的 x64 .NET 安装复制配套的 .NET 8 与 Windows Desktop 运行时。可用 `--dotnet-root` 指定安装位置。要重复烹制或暂存，请指定新的输出目录。

有硬件光追的 Windows 机器可在源码目录对实际 ZIP 运行回归。测试会在 `.build` 中生成两份临时 GLB、独立解压软件，依次拖入两份几何，并检查从 UE 读回的画面和随包运行库的实际加载路径。

```powershell
python tests/verify_embedded_scene.py dist/HumanDuck-0.1-clean-Lumen-win-x64.zip
```

可追加 `--model "自己的模型.glb"`，同时验证从文件启动和该模型的画面回读。

## UE 编辑器与离线装配

UE 联动使用本机 UE 5.8、与它匹配的插件及自备的角色资产。有完整安装时，可在源码目录构建 UE 接收插件或 Identity 桥接模块：

```powershell
.\Build-HumanDuckUE.ps1 -EngineRoot $enginePath -BundleDirectory .build/app/UE/HumanDuckOffline
.\Build-HumanDuckIdentity.ps1 -EngineRoot $enginePath -OutputDirectory .build/app/UE/IdentityBridge
```

在桌面软件中设置 UE 目标，再进行离线装配或渲染。要烹制带专属蓝图、材质和毛发的角色工程，可针对自己的装配结果运行 `Build-HumanDuckEmbeddedPreview.ps1`，再以其 `Saved/Cooked/Windows` 为输入运行 `Build-HumanDuckEmbeddedRuntime.ps1`。跟踪图像所用的推理模型也需自备。

## 许可与反馈

HumanDuck 原创代码采用 [MIT 许可证](LICENSE)。内嵌 Unreal Engine 运行时适用单独的 [运行时许可](LUMEN-EULA.md)，其他组件见 [第三方声明](THIRD_PARTY_NOTICES.md)。

遇到预览或导入问题，可以在 [Issues](https://github.com/NongNongYaEr/HumanDuck/issues) 留下软件版本、显卡型号、文件格式和复现步骤。
