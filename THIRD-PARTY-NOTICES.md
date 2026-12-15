# 第三方组件声明

RemotePrint 自身的许可见仓库根目录的 `LICENSE`。下面是随发布包一起分发的第三方组件。

## LibreOffice

- **用在什么地方**：服务端的完整包里带着 LibreOffice 26.8.3 的官方安装包（`LibreOffice_26.8.3_Win_x86-64.msi`，The Document Foundation 出品），安装时原样静默安装，没有做任何修改；升级包不带它。服务端在运行时通过命令行调用它，把 Word、Excel 文档转成 PDF；RemotePrint 自己的代码和文件里不包含 LibreOffice 的任何组成部分。
- **许可**：Mozilla Public License 2.0（MPL 2.0）。许可全文见 <https://www.libreoffice.org/about-us/licenses/>。
- **源码**：同版本的源码在官方下载页获取，<https://www.libreoffice.org/download/download-libreoffice/>（选 26.8.3，下载「Source code」）；也可以从官方代码库 <https://gerrit.libreoffice.org/> 获取。
- **卸载**：卸载 RemotePrint 服务端不会卸载 LibreOffice，它作为独立的产品留在系统里，可以在「设置 → 应用」里单独卸载。
