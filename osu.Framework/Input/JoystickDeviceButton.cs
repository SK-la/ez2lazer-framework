// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;

namespace osu.Framework.Input
{
    /// <summary>
    /// 带设备标识的手柄按键事件（多同型号手柄互不合流）。
    /// </summary>
    public readonly struct JoystickDeviceButton
    {
        /// <summary>
        /// SDL 实例 ID（重插可能变化）。
        /// </summary>
        public readonly uint InstanceId;

        /// <summary>
        /// 设备型号 GUID 字符串。
        /// </summary>
        public readonly string Guid;

        /// <summary>
        /// 稳定设备唯一键（由 GUID + Serial/Path 派生，用于区分同型号多台设备）。
        /// </summary>
        public readonly string DeviceKey;

        /// <summary>
        /// 人类可读设备名。
        /// </summary>
        public readonly string Name;

        /// <summary>
        /// 触发的手柄按键。
        /// </summary>
        public readonly JoystickButton Button;

        /// <summary>
        /// 是否为按下事件（<c>false</c> 表示松开或设备断开释放）。
        /// </summary>
        public readonly bool IsPressed;

        public JoystickDeviceButton(uint instanceId, string? guid, string? deviceKey, string? name, JoystickButton button, bool isPressed)
        {
            InstanceId = instanceId;
            Guid = guid ?? string.Empty;
            DeviceKey = string.IsNullOrEmpty(deviceKey) ? Guid : deviceKey;
            Name = name ?? string.Empty;
            Button = button;
            IsPressed = isPressed;
        }
    }

    internal static class JoystickDeviceButtonState
    {
        internal static bool IsPressedByAnyOtherDevice(JoystickButton button, IEnumerable<HashSet<JoystickButton>> otherDeviceButtons)
        {
            foreach (var pressedButtons in otherDeviceButtons)
            {
                if (pressedButtons.Contains(button))
                    return true;
            }

            return false;
        }
    }
}
