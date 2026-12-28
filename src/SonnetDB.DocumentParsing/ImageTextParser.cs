using SonnetDB.SemanticContent;
using Tesseract;

namespace SonnetDB.DocumentParsing;

internal static class ImageTextParser
{
    private static readonly SemaphoreSlim Slots = new(2, 2);
    private static readonly Lazy<OcrModel> Model = new(LoadLocalModel);

    private static OcrModel LoadLocalModel()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "tessdata", "fast");
        if (!File.Exists(Path.Combine(directory, "chi_sim.traineddata"))
            || !File.Exists(Path.Combine(directory, "eng.traineddata")))
            throw new FileNotFoundException("缺少本地 OCR 模型。");
        return OcrModel.Load(directory, "chi_sim", "eng");
    }

    internal static async Task ReadAsync(Stream input, string part, DocumentText output)
    {
        await Slots.WaitAsync(output.Token).ConfigureAwait(false);
        try
        {
            output.NextPart();
            var limits = new OcrLimits
            {
                MaxInputBytes = output.Limits.MaxBytes,
                MaxImagePixels = output.Limits.MaxImagePixels,
                MaxImageDimension = 12_000,
                MaxPages = 1,
                PageTimeout = output.Limits.MaxDuration,
            };
            using var engine = new OcrEngine(Model.Value, new OcrOptions { Limits = limits });
            var page = await engine.RecognizeAsync(input, null, output.Token).ConfigureAwait(false);
            output.Add(page.Text, new(SemanticContentSourceKind.Image, part));
        }
        finally
        {
            Slots.Release();
        }
    }
}
