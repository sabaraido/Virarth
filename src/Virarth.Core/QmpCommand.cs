using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Virarth;

/// <summary>
/// One-off commands on the QMP monitor that 'virarthctl start' keeps for itself (the GUI holds the other
/// one for input). QMP takes one client per monitor, so each command opens its own short connection.
/// </summary>
public static class QmpCommand
{
    /// <summary>Runs a command; returns null on success, else QMP's error message.</summary>
    public static string? Execute(int port, string command, JsonObject? arguments = null)
    {
        var request = new JsonObject { ["execute"] = command };
        if (arguments is not null) request["arguments"] = arguments;
        try
        {
            using var tcp = new TcpClient();
            if (!tcp.ConnectAsync("127.0.0.1", port).Wait(2000)) return "QEMU's monitor did not answer";
            var stream = tcp.GetStream();
            stream.ReadTimeout = 10000;
            var reader = new StreamReader(stream, Encoding.UTF8);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            reader.ReadLine();                                       // greeting
            writer.WriteLine("""{"execute":"qmp_capabilities"}""");
            reader.ReadLine();
            writer.WriteLine(request.ToJsonString());
            while (reader.ReadLine() is { } line)
            {
                var reply = JsonNode.Parse(line);
                if (reply?["event"] is not null) continue;
                return reply?["error"]?["desc"]?.GetValue<string>();
            }
            return "QEMU closed the monitor";
        }
        catch (Exception e) when (e is IOException or SocketException or AggregateException)
        {
            return e.Message;
        }
    }

    // The CD drive is the secondary master (index=2), which QEMU names ide1-cd0.
    const string CdDrive = "ide1-cd0";

    // Drive A: (if=floppy, index=0).
    const string FloppyDrive = "floppy0";

    /// <summary>Puts an ISO in the running VM's CD drive, or empties it (iso null).</summary>
    public static string? ChangeCd(int port, string? iso) => Change(port, CdDrive, iso);

    /// <summary>Puts a floppy image in the running VM's drive A:, or empties it (image null). A 1.23MB image
    /// goes in as its 1.44MB copy (FloppyImages).</summary>
    public static string? ChangeFloppy(int port, string? image) =>
        Change(port, FloppyDrive, image is null ? null : FloppyImages.ForQemu(image));

    static string? Change(int port, string drive, string? file) => file is null
        ? Execute(port, "eject", new JsonObject { ["device"] = drive, ["force"] = true })
        : Execute(port, "blockdev-change-medium",
            new JsonObject { ["device"] = drive, ["filename"] = file, ["format"] = "raw" });
}
