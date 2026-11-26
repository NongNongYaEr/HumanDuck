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

## 许可与反馈

HumanDuck 原创代码采用 [MIT 许可证](LICENSE)。内嵌 Unreal Engine 运行时适用单独的 [运行时许可](LUMEN-EULA.md)，其他组件见 [第三方声明](THIRD_PARTY_NOTICES.md)。

遇到预览或导入问题，可以在 [Issues](https://github.com/NongNongYaEr/HumanDuck/issues) 留下软件版本、显卡型号、文件格式和复现步骤。
