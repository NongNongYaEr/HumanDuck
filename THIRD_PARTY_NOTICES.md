# 第三方组件

| 组件 | 项目中使用的内容 | 随附许可文本 |
| --- | --- | --- |
| Epic Games OpenRigLogic 5.8，提交 `d3d329bbd6992ac38adc1c1b24203ceb998f75c0` | DNA / RigLogic 读写与求值的 C++ 源码及头文件 | 源码包 `third_party/OpenRigLogic/LICENSE`，Windows 包 `OpenRigLogic-LICENSE.txt` |
| Niels Lohmann JSON for Modern C++ 3.11.2 | DNA 桥接使用的 C++ 头文件 | 源码包 `third_party/nlohmann/LICENSE.MIT`，Windows 包 `nlohmann-LICENSE.txt` |
| Face Board 参考布局 | 表情控制面板的控件坐标和行程 | 源码包 `src/HumanDuck/FaceBoardLayout-NOTICE.txt`，Windows 包 `FaceBoardLayout-NOTICE.txt` |
| Epic Games Unreal® Engine 5.8 | 完整版中的编译后渲染运行时、着色器和引擎运行资源 | 完整版 `Lumen/Windows/NOTICES.txt` 和 `Licenses/UnrealEngine/`，引擎适用 Epic 的 Unreal Engine 许可协议 |
| Microsoft .NET | 完整版中的 x64 .NET 和 Windows Desktop 运行时 | 完整版 `Licenses/dotnet-LICENSE.txt` 和 `Licenses/dotnet-ThirdPartyNotices.txt` |
| Microsoft Visual C++ Redistributable | 完整版的 x64 VC143 运行库 | Microsoft Visual Studio 的可再发行组件条款 |

OpenRigLogic 采用的上游来源为 [EpicGames/OpenRigLogic](https://github.com/EpicGames/OpenRigLogic)。JSON 头文件来源为 [nlohmann/json](https://github.com/nlohmann/json)。面板参考布局的来源见随附的 Face Board 声明。

JSON 头文件中另有以下 MIT 版权标注。对应许可全文随 nlohmann 组件提供。

- Copyright 2008–2009 Björn Hoehrmann，UTF-8 解码。
- Copyright 2009 Florian Loitsch，浮点格式化。
- Copyright 2016–2021 Evan Nemerson，Hedley。
- Copyright 2018 The Abseil Authors，C++ 工具模板。

Human鸭 uses Unreal® Engine. Unreal® is a trademark or registered trademark of Epic Games, Inc. in the United States of America and elsewhere. Unreal® Engine, Copyright 1998–2026, Epic Games, Inc. All rights reserved.

引擎的使用与分发适用 [Unreal Engine 许可协议](https://www.unrealengine.com/eula/unreal)。VC++ 运行库的分发说明见 [Microsoft Visual C++ 可再发行文件](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files?view=msvc-170)。

HumanDuck 原创代码采用 MIT 许可证。完整包中附带的 UE 和 Microsoft 运行组件遵照各自的许可分发。[原创代码许可证](LICENSE) · [完整版运行时最终用户许可](LUMEN-EULA.md)
