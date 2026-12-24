using System;
using System.Buffers.Binary;
using System.Text.Json;
using QRCoder;

namespace NuvioDrop.Windows;

internal static class Pairing
{
    internal static byte[] Png(Receiver receiver)
    {
        string payload=JsonSerializer.Serialize(new {name=Environment.MachineName,url=receiver.Url,pin=receiver.Pin,key=receiver.Key,nearby=receiver.NearbyAvailable});
        using var code=QRCodeGenerator.GenerateQrCode(payload,QRCodeGenerator.ECCLevel.M);
        using var png=new PngByteQRCode(code);
        return png.GetGraphic(8);
    }
    internal static (int PixelWidth,int PixelHeight) Code(Receiver receiver)
    {
        byte[] png=Png(receiver);
        return (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16,4)),BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20,4)));
    }
}
