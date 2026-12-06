// Stands in for an rs1729 decoder in tests: consumes interleaved float32 IQ on stdin and
// emits the same one-object-per-line JSON on stdout. Behaviour is driven by environment
// variables so tests can force crashes and control frame output.
using System.Globalization;

var framesBeforeExit = ReadInt("STUB_FRAMES_BEFORE_EXIT", 0);
var exitCode = ReadInt("STUB_EXIT_CODE", 0);
var bytesPerFrame = ReadInt("STUB_BYTES_PER_FRAME", 4096);
var emitGarbage = Environment.GetEnvironmentVariable("STUB_EMIT_GARBAGE") == "1";

Console.Error.WriteLine($"stub decoder started: {string.Join(' ', args)}");

using var input = Console.OpenStandardInput();
var buffer = new byte[bytesPerFrame];
var frame = 0;
var consumed = 0;

while (true)
{
    var read = input.Read(buffer, 0, buffer.Length);
    if (read <= 0)
    {
        break;
    }

    consumed += read;
    if (consumed < bytesPerFrame)
    {
        continue;
    }

    consumed = 0;
    frame++;

    if (emitGarbage)
    {
        Console.WriteLine("[DBG] not json at all");
        Console.WriteLine("{ truncated json");
    }

    var timestamp = DateTimeOffset.UnixEpoch.AddSeconds(frame);
    var latitude = (52.0 + (frame * 0.001)).ToString("F5", CultureInfo.InvariantCulture);
    var altitude = (1000 + (frame * 5.0)).ToString("F5", CultureInfo.InvariantCulture);

    Console.WriteLine(
        $$"""{ "type": "RS41", "frame": {{frame}}, "id": "V1234567", "datetime": "{{timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture)}}Z", "lat": {{latitude}}, "lon": 13.50000, "alt": {{altitude}}, "vel_h": 8.5, "heading": 92.3, "vel_v": 5.1, "sats": 9, "bt": 21600, "batt": 2.85, "temp": -12.4, "humidity": 43.2, "pressure": 899.12, "subtype": "RS41-SG", "freq": 403000 }""");
    Console.Out.Flush();

    if (framesBeforeExit > 0 && frame >= framesBeforeExit)
    {
        Console.Error.WriteLine("stub decoder exiting");
        return exitCode;
    }
}

return 0;

static int ReadInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;
