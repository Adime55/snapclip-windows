using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SnapClip.App.Services;

/// <summary>
/// Windows 10/11 系统原生离线中英文 OCR 引擎（零联网、零云端上传）
/// </summary>
public static class OcrService
{
    public static async Task<string> RecognizePngBytesAsync(byte[] pngBytes)
    {
        if (pngBytes.Length == 0) return string.Empty;

        using var ras = new InMemoryRandomAccessStream();
        await ras.WriteAsync(pngBytes.AsBuffer());
        ras.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(ras);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

        OcrEngine? engine = null;
        try
        {
            var zhLang = new Language("zh-Hans-CN");
            if (OcrEngine.IsLanguageSupported(zhLang))
            {
                engine = OcrEngine.TryCreateFromLanguage(zhLang);
            }
        }
        catch { }

        engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            throw new InvalidOperationException("当前 Windows 未安装可用的系统 OCR 语言包，请在 Windows 设置中启用简体中文语言包。");
        }

        var result = await engine.RecognizeAsync(softwareBitmap);
        if (result.Lines.Count == 0) return string.Empty;
        return string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    public static async Task<string> RecognizeImageFileAsync(string imagePath)
    {
        if (!File.Exists(imagePath)) return string.Empty;
        var bytes = await File.ReadAllBytesAsync(imagePath);
        return await RecognizePngBytesAsync(bytes);
    }
}
