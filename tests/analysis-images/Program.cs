using System.Text.Json;
using Microsoft.Extensions.AI;

var png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
Check(AnalysisImages.TryValidate([png], out var images, out _), "PNG rejected");
Check(AnalysisImages.TryValidate(null, out _, out _), "Text-only rejected");
foreach (var invalid in new[] {
    new[] { "https://example.com/image.png" }, new[] { "data:image/svg+xml;base64,PHN2Zz4=" },
    new[] { "data:image/png;base64,SGVsbG8=" }, new[] { "data:image/png;base64,=bad=" },
    new[] { png, png, png, png, png }, new[] { "data:image/png;base64," + new string('A', 6 * 1024 * 1024) }
}) Check(!AnalysisImages.TryValidate(invalid, out _, out _), "Invalid image accepted");
var large = new byte[3 * 1024 * 1024];
Convert.FromBase64String(png.Split(',')[1]).CopyTo(large, 0);
var largePng = "data:image/png;base64," + Convert.ToBase64String(large);
Check(!AnalysisImages.TryValidate([largePng, largePng, largePng], out _, out _), "Total size limit missed");
var restored = AnalysisImages.Read(JsonSerializer.Serialize(images));
var message = AnalysisImages.Message(ChatRole.User, "分析截图", restored);
Check(message.Contents.OfType<DataContent>().Single().Uri == png, "SDK lost image");
using var raw = JsonDocument.Parse(JsonSerializer.Serialize(AnalysisImages.RawContent(message)));
Check(raw.RootElement[0].GetProperty("text").GetString() == "分析截图", "Lost question");
Check(raw.RootElement[1].GetProperty("image_url").GetProperty("url").GetString() == png, "Raw provider lost image");
Check((string)AnalysisImages.RawContent(AnalysisImages.Message(ChatRole.User, "纯文字")) == "纯文字", "Text compatibility broken");
Console.WriteLine("PASS: image limits, validation, history round-trip, SDK and OpenAI payloads, text compatibility");
