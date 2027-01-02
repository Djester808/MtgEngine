namespace ScanServerSpike;

/// <summary>
/// Cost of one scan by rule, not by a call. An image is ceil(w/28) * ceil(h/28) visual tokens
/// (Anthropic's vision documentation; the model in use takes up to 2,576 px and 4,784 tokens, so a
/// frame within CardScanImage's caps is never shrunk). Prices are the published ones per million
/// tokens as of December 2026 and have to be checked again before they are quoted.
/// </summary>
internal static class VisionCost
{
    private const double In = 2.00, Out = 10.00;      // Sonnet 5.5, the configured CardVision model
    private const double SmallIn = 0.10, SmallOut = 0.50; // Haiku 5.5, the cheapest current one

    public static int ImageTokens(int width, int height) => (width + 27) / 28 * ((height + 27) / 28);

    public static void Run()
    {
        // The fixed prompt in CardVisionService is about 1,500 characters; 3 characters a token is the
        // cautious end. Not counted by the API: that needs a key.
        const int prompt = 500;
        Console.WriteLine("frame                         | image tokens | input $ | 150 tokens out | 600 out | 2,048 out (cap) | small model, 600 out");
        foreach (var (name, w, h) in new[]
        {
            ("largest allowed, 1568 x 1568", 1568, 1568), ("today, 4:3, 1568 x 1176", 1568, 1176), ("today, 16:9, 1568 x 882", 1568, 882),
            ("card only, 1000 x 1400", 1000, 1400), ("card only, 750 x 1050", 750, 1050), ("card only, 500 x 700", 500, 700),
            ("name + number strips, 1000 x 300", 1000, 300),
        })
        {
            var image = ImageTokens(w, h);
            var input = (image + prompt) * In / 1e6;
            string Total(int output) => (input + output * Out / 1e6).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine($"{name,-32} | {image,6} | {input:0.0000} | {Total(150)} | {Total(600)} | {Total(2048)} | {(image + prompt) * SmallIn / 1e6 + 600 * SmallOut / 1e6:0.00000}");
        }
        // What one account can spend in a day under the limits of today and of the proposal.
        var worst = (ImageTokens(1568, 1568) + prompt) * In / 1e6 + 2048 * Out / 1e6;
        Console.WriteLine($"one account, one day, every scan at the cap: today 20 + 10 a minute = {20 + 10 * 60 * 24:N0} scans = ${(20 + 10 * 60 * 24) * worst:N0}; at 50 a day = ${50 * worst:0.00}");
    }
}
