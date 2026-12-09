using System;using System.Linq;using System.Globalization;
public static class FluxPacket
{
    public const int Length = 12;
    private static readonly byte[] Header = [0x55, 0xAA, 0x01, 0x01, 0x06];

    public static byte[] Build(double? cpuC, double? gpuC)
    {
        var packet = new byte[Length];
        Header.CopyTo(packet, 0);
        Digits(cpuC, packet, 5);
        Digits(gpuC, packet, 8);
        var sum = 0;
        for (var i = 0; i < Length - 1; i++)
        {
            sum += packet[i];
        }

        packet[Length - 1] = (byte)(sum & 0xFF);
        return packet;
    }

    public static string Hex(byte[] packet) => string.Join(' ', packet.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>A missing value is sent as 00.0 (the display has no "unknown"); values are clamped to 0..99.9.</summary>
    private static void Digits(double? celsius, byte[] packet, int offset)
    {
        var tenths = celsius is double c && double.IsFinite(c) ? (int)Math.Round(Math.Clamp(c, 0, 99.9) * 10, MidpointRounding.AwayFromZero) : 0;
        packet[offset] = (byte)(tenths / 100);
        packet[offset + 1] = (byte)(tenths / 10 % 10);
        packet[offset + 2] = (byte)(tenths % 10);
    }
}


public static class P { public static void Main(){
 foreach (var (c,g) in new (double?,double?)[]{(12.3,45.6),(99.9,0.0),(0.0,45.6),(null,45.6)})
  Console.WriteLine($"{c?.ToString() ?? "null"}/{g}: {FluxPacket.Hex(FluxPacket.Build(c,g))}"); } }