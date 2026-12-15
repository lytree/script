#!/usr/bin/env dotnet run
#:include ../../env.cs

#:package RapidOCRSharpOnnx@1.0.7
#:package Microsoft.ML.OnnxRuntime@1.26.0
#:package OpenCvSharp4@4.13.0.20260427
#:package OpenCvSharp4.runtime.win@4.13.0.20260302
#:package OpenCvSharp4.Extensions@4.13.0.20260427
#:package PDFtoImage@*

// ============================================================
// ocr.cs — 图片 / PDF 文字识别（RapidOCR PP-OCRv5）
//
// 用法:
//   dotnet run src/pdf/ocr.cs -- <图片或PDF路径> [--page N] [--dpi 200] [--out 文件] [--debug-dir 目录] [--help] [--version]
//
// 参数:
//   <路径>          必填，图片（png/jpg/bmp/webp）或 PDF 文件；PDF 自动逐页渲染后识别
//   --page N        只处理第 N 页（1 基，仅 PDF 生效），不指定则处理全部页
//   --dpi N         PDF 渲染 DPI，默认 200
//   --out 文件      结果写入文件（默认输出到控制台）
//   --debug-dir 目录 保存渲染出的中间页图片，便于排查识别问题
//   --help  / -h    显示帮助
//   --version       显示版本
//
// 退出码: 0 成功 / 1 一般错误 / 2 参数错误
//
// 模型: 仓库 models/RapidOCR/onnx/PP-OCRv5（det/rec/cls server 模型）
// ============================================================

using System.Text;
using OpenCvSharp;
using RapidOCRSharpOnnx;
using RapidOCRSharpOnnx.Configurations;
using RapidOCRSharpOnnx.Providers;
using RapidOCRSharpOnnx.Utils;

const string Version = "1.0.0";
const string Help = """
ocr — 图片 / PDF 文字识别（RapidOCR PP-OCRv5）

用法:
  dotnet run src/pdf/ocr.cs -- <图片或PDF路径> [选项]

选项:
  --page <N>       只处理第 N 页（1 基，仅 PDF）
  --dpi <N>        PDF 渲染 DPI（默认 200）
  --out <file>     结果写入文件而非控制台
  --debug-dir <dir> 保存渲染出的中间页图片
  --help, -h       显示本帮助
  --version        显示版本
""";

const string ImageExt = ".png|.jpg|.jpeg|.bmp|.webp|.tif|.tiff";

// ---- 解析命令行参数 ----
var argsList = args.ToList();
if (argsList.Contains("--help") || argsList.Contains("-h"))
{
    Console.WriteLine(Help);
    return;
}
if (argsList.Contains("--version"))
{
    Console.WriteLine($"ocr {Version}");
    return;
}

string? GetOption(string name)
{
    int i = argsList.IndexOf(name);
    return i >= 0 && i + 1 < argsList.Count ? argsList[i + 1] : null;
}

var inputs = argsList.Where(a => !a.StartsWith("-")
    && (argsList.IndexOf(a) == 0 || (argsList.IndexOf(a) > 0 && argsList[argsList.IndexOf(a) - 1] is not ("--page" or "--dpi" or "--out" or "--debug-dir")))).ToList();
if (inputs.Count == 0)
{
    Console.Error.WriteLine("[参数错误] 缺少图片或 PDF 路径。用 --help 查看用法。");
    Environment.Exit(2);
}
string inputPath = inputs[0];
if (!File.Exists(inputPath))
{
    Console.Error.WriteLine($"[参数错误] 文件不存在: {inputPath}");
    Environment.Exit(2);
}

string mode = GetOption("--mode") ?? "";
string? outPath = GetOption("--out");
string? debugDir = GetOption("--debug-dir");
int? pageNum = GetOption("--page") is { } p && int.TryParse(p, out var n) ? n : null;
int dpi = GetOption("--dpi") is { } d && int.TryParse(d, out var dd) ? dd : 200;

if (debugDir is not null) Directory.CreateDirectory(debugDir);

// ---- 初始化 OCR 引擎（模型路径相对仓库根解析）----
string modelsRoot = Path.Combine(Path.EntryPointModelsPath(), "RapidOCR", "onnx", "PP-OCRv5");
string detPath = Path.Combine(modelsRoot, "det", "ch_PP-OCRv5_det_server.onnx");
string recPath = Path.Combine(modelsRoot, "rec", "ch_PP-OCRv5_rec_server.onnx");
string clsPath = Path.Combine(modelsRoot, "cls", "ch_PP-LCNet_x1_0_textline_ori_cls_server.onnx");
if (!File.Exists(detPath) || !File.Exists(recPath) || !File.Exists(clsPath))
{
    Console.Error.WriteLine($"[错误] OCR 模型缺失，请确认目录: {modelsRoot}");
    Environment.Exit(1);
}

using RapidOCRSharp ocr = new(new ExecutionProviderCPU(
    new OcrConfig(detPath, recPath, LangRec.CH, OCRVersion.PPOCRV5, clsPath)));
Console.Error.WriteLine("🚀 OCR 引擎初始化完成");

var sb = new StringBuilder();

try
{
    string ext = Path.GetExtension(inputPath).ToLowerInvariant();
    bool isPdf = ext == ".pdf";

    List<string> pageImages = new();
    if (isPdf)
    {
        // PDF：渲染为目标页图片
        byte[] pdfBytes = await File.ReadAllBytesAsync(inputPath);
        int first = pageNum ?? 1;
        int last = pageNum ?? PDFtoImage.Conversion.GetPageCount(pdfBytes, null);
        Console.Error.WriteLine($"[信息] PDF 共 {last} 页，渲染 DPI={dpi}");
        for (int i = first; i <= last; i++)
        {
            using var skBitmap = PDFtoImage.Conversion.ToImage(pdfBytes, new Index(i - 1), null,
                new PDFtoImage.RenderOptions { Dpi = dpi });
            string tmp = Path.Combine(Path.GetTempPath(), $"ocr-{Guid.NewGuid():N}.png");
            using var skData = skBitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
            using var skStream = File.OpenWrite(tmp);
            skData.SaveTo(skStream);
            pageImages.Add(tmp);
            if (debugDir is not null)
                File.Copy(tmp, Path.Combine(debugDir, $"page-{i:D3}.png"), overwrite: true);
        }
    }
    else
    {
        pageImages.Add(inputPath);
    }

    // 逐页识别
    int pageNo = firstPageNo(isPdf, pageNum);
    foreach (string img in pageImages)
    {
        using var mat = Cv2.ImRead(img, ImreadModes.Color);
        if (mat.Empty())
        {
            sb.AppendLine($"===== 第 {pageNo} 页 [读取失败] =====");
            pageNo++;
            continue;
        }
        var result = ocr.RecognizeTextSeq(mat);
        sb.AppendLine($"===== 第 {pageNo} 页 =====");
        var items = result?.RecResult?.Data;
        if (items is { Length: > 0 })
            foreach (var item in items)
                sb.AppendLine(item.Label);
        sb.AppendLine();
        Console.Error.WriteLine($"[信息] 第 {pageNo} 页识别完成，{items?.Length ?? 0} 行");
        pageNo++;
        if (img != inputPath) File.Delete(img);
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[错误] 识别失败: {ex.Message}");
    Environment.Exit(1);
}

// ---- 输出 ----
string text = sb.ToString();
if (outPath is not null)
{
    File.WriteAllText(outPath, text);
    Console.WriteLine($"[完成] 已写入: {outPath}");
}
else
{
    Console.Write(text);
}

static int firstPageNo(bool isPdf, int? pageNum) => isPdf ? (pageNum ?? 1) : 1;
