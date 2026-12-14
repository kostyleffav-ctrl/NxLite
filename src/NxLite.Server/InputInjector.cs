using System.Runtime.InteropServices;
using NxLite.Protocol;
using static NxLite.Server.Native;

namespace NxLite.Server;

/// <summary>Эмуляция мыши и клавиатуры через SendInput.</summary>
sealed class InputInjector(int screenWidth, int screenHeight)
{
    private volatile int _sw = screenWidth, _sh = screenHeight;

    /// <summary>Вызывается при смене разрешения (поток ввода и поток кадров разные).</summary>
    public void SetScreenSize(int width, int height)
    {
        _sw = width;
        _sh = height;
    }

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();
    private readonly INPUT[] _one = new INPUT[1];

    public void MouseMove(int x, int y)
    {
        int sw = _sw, sh = _sh;
        x = Math.Clamp(x, 0, sw - 1);
        y = Math.Clamp(y, 0, sh - 1);
        // Абсолютные координаты в SendInput нормированы в диапазон 0..65535.
        int nx = (int)Math.Round(x * 65535.0 / Math.Max(1, sw - 1));
        int ny = (int)Math.Round(y * 65535.0 / Math.Max(1, sh - 1));
        Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, nx, ny, 0);
    }

    public void MouseButton(MouseBtn button, bool down)
    {
        uint flags = button switch
        {
            MouseBtn.Left => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            MouseBtn.Right => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            MouseBtn.Middle => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => 0,
        };
        if (flags != 0) Mouse(flags, 0, 0, 0);
    }

    public void MouseWheel(int delta) => Mouse(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)delta));

    public void Key(ushort vk, bool down)
    {
        uint flags = down ? 0 : KEYEVENTF_KEYUP;
        if (IsExtended(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        _one[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = (ushort)MapVirtualKey(vk, 0), // MAPVK_VK_TO_VSC — некоторые программы смотрят на скан-код
                    dwFlags = flags,
                },
            },
        };
        SendInput(1, _one, InputSize);
    }

    private void Mouse(uint flags, int dx, int dy, uint data)
    {
        _one[0] = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } },
        };
        SendInput(1, _one, InputSize);
    }

    // Клавиши с префиксом E0: без флага EXTENDED стрелки превращаются в цифры NumPad и т. п.
    private static bool IsExtended(ushort vk) => vk switch
    {
        0x21 or 0x22 or 0x23 or 0x24 => true,        // PgUp PgDn End Home
        0x25 or 0x26 or 0x27 or 0x28 => true,        // стрелки
        0x2C or 0x2D or 0x2E => true,                // PrintScreen Insert Delete
        0x5B or 0x5C or 0x5D => true,                // LWin RWin Apps
        0x6F => true,                                // NumPad /
        0x90 => true,                                // NumLock
        0xA3 or 0xA5 => true,                        // RCtrl RAlt
        _ => false,
    };
}
