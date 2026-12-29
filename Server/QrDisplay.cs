using QRCoder;

namespace VRCX.Server;

internal static class QrDisplay
{
    internal static void Print(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using var qr = new AsciiQRCode(data);
        var terminal = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("TERM") != "dumb";
        var lines = qr.GetGraphicSmall(drawQuietZones: true, invert: true, endOfLine: "\n").TrimEnd('\n').Split('\n');
        if (terminal && (Console.WindowWidth > 0 && Console.WindowWidth <= lines[0].Length ||
                         Console.WindowHeight > 0 && Console.WindowHeight < lines.Length + 3))
            Console.WriteLine($"Enlarge the terminal to at least {lines[0].Length + 1} columns and {lines.Length + 3} rows to view the QR.");
        foreach (var line in lines)
        {
            // In this QRCoder mode, spaces form the quiet zone and blocks carry dark modules.
            Console.WriteLine(terminal ? $"\u001b[30;107m{line}\u001b[0m" : line);
        }
    }

    // Redirect stdout to a local HTML file, never serve the pairing key on a web endpoint.
    internal static string ImagePage(string code)
    {
        using var data = QRCodeGenerator.GenerateQrCode(code, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        var image = Convert.ToBase64String(qr.GetGraphic(12));
        return $"""
            <!doctype html>
            <html lang="en"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'">
            <title>VRCX server pairing</title>
            <body style="font:16px system-ui;text-align:center;background:#171717;color:white">
            <h1>Pair with VRCX Server</h1>
            <img style="width:min(88vw,70vh,780px);image-rendering:pixelated" alt="Private VRCX pairing QR" src="data:image/png;base64,{image}">
            <p>This QR grants VRChat account access and database sync. Scan privately with VRCX Mobile and delete this file after pairing.</p>
            </body></html>
            """;
    }
}
