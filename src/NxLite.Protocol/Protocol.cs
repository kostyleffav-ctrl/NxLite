namespace NxLite.Protocol;

/// <summary>
/// Формат кадра на проводе (TCP, без шифрования):
///   [type : 1 байт][length : int32 LE][payload : length байт]
///
/// Схема обмена:
///   C → S  Auth        (version, password)
///   S → C  AuthResult  (ok, message)
///   S → C  Hello       (version, width, height, cacheSlots)
///   далее в цикле:
///   S → C  TileData / TileCached ... FrameEnd(frameNo)
///   C → S  FrameAck(frameNo)              — управление потоком
///   C → S  MouseMove / MouseButton / MouseWheel / Key — в любой момент
/// </summary>
public enum MsgType : byte
{
    // рукопожатие
    Auth = 1,
    AuthResult = 2,
    Hello = 3,

    // сервер → клиент: изображение
    TileData = 10,   // x, y, w, h, slot, codec, bytes…  — новый тайл, клиент кладёт его в кэш под номером slot
    TileCached = 11, // x, y, slot                        — тайл уже есть в кэше клиента, рисовать из slot
    FrameEnd = 12,   // frameNo

    // клиент → сервер: управление
    FrameAck = 20,    // frameNo
    MouseMove = 21,   // x, y  (координаты удалённого экрана)
    MouseButton = 22, // button, down
    MouseWheel = 23,  // delta
    Key = 24,         // virtualKey (ushort), down
}

public enum TileCodec : byte
{
    Jpeg = 1,
    Png = 2,
}

public enum MouseBtn : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
}

public static class ProtocolInfo
{
    public const int Version = 1;
    public const int DefaultPort = 4000;
    public const int MaxMessageSize = 32 * 1024 * 1024;
}
