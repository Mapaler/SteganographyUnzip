# SteganographyUnzip

网友都用的各种多层隐写压缩包，解压起来特别麻烦，于是写个自动化一点的工具。

目前程序编码基本使用 Copilot 完成，我主要负责逻辑梳理。

## 推荐用法
在 Total Commander 里设置`suz -o "%T " %P%S`，可以将当前选中文件解压到对面文件夹。当然需要你的文件名里有密码，或者使用`--password-file`传入文本文件。

<div align="center">
  <video src="https://github.com/user-attachments/assets/81efac16-48de-4810-b5e5-a819c55b78ff" width="70%" poster=""> </video>
</div>

## 详细用法
<pre>
Description:
  自动解压隐写压缩包和多层压缩包。

Usage:
  suz <archives>... [options]

Arguments:
  <archives>  要解压的文件列表

Options:
  -p, --password <password>        解压密码
  -o, --output-dir <output-dir>    最终解压目标目录，默认为压缩包同目录
  --temp-dir <temp-dir>            多层压缩包中间文件临时暂存目录（有条件可设置到内存盘，以减少磁盘磨损） [default: 系统临时目录]
  --password-file <password-file>  从文本文件读取密码列表（每行一个密码）
  --max-nesting-level <max-nesting-level>  最大嵌套解压层数（默认 5）
  --output-subfolder               为每个输入文件创建同名输出子文件夹
  --delete-orig-file               【危险！】解压完成后删除原始文件
  --use-clipboard                  从剪贴板读取密码（需为纯文本）
  -?, -h, --help                   Show help and usage information
  --version                        Show version information
</pre>

### 密码候选策略：
1. 命令行参数`-p`提供的指定密码。
2. 文件路径内（比如文件名或文件夹名）存在“解压码：XXX”的无空格密码。
3. 剪贴板密码（如果打开开关）
4. 命令行参数`--password-file`传入的文本文件内，每行一个密码，可作为常用密码候选库。

## 2.0 变化内容
解压从 1.x 的使用 shell 调用 7z.exe，更改为由 [SharpCompress](https://www.nuget.org/packages/sharpcompress/) 库直接完成，无需安装或调用外部解压程序。
