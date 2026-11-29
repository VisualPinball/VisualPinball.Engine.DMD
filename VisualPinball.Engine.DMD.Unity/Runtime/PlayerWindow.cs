// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: MIT
// Licensed under MIT. See https://opensource.org/license/mit.

using System;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace VisualPinball.Engine.DMD.Unity
{
	/// <summary>
	/// The window the player draws the game in, which the native DMD window must stay above where they overlap. Without
	/// "Keep on top", the player's window covered it each time it took the focus, such as when the game started.
	/// </summary>
	internal static class PlayerWindow
	{
		private const string UnityWindowClass = "UnityWndClass"; // the player's own; the DMD's and other outputs' have their own
		private static IntPtr _window;

		/// <summary>Whether the native DMD window stays on top: as set, and always where it lies over the player's window.</summary>
		internal static bool OnTop(bool stayOnTop, RectInt window, RectInt? player)
			=> stayOnTop || player is { } bounds && bounds.Overlaps(window);

		internal static bool OnTop(bool stayOnTop, int left, int top, int width, int height)
			=> stayOnTop || OnTop(false, new RectInt(left, top, width, height), Bounds());

		/// <summary>
		/// Where the player's window is on the desktop, in physical pixels. Null in the editor, on other platforms, while it is
		/// minimized or hidden, and in exclusive fullscreen, which no window shows over, like the Player's own outputs.
		/// </summary>
		internal static RectInt? Bounds()
		{
			try {
				if (Application.platform != RuntimePlatform.WindowsPlayer || Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen) return null;
				if (_window == IntPtr.Zero || !IsWindow(_window)) _window = Find();
				if (_window == IntPtr.Zero || !IsWindowVisible(_window) || IsIconic(_window)) return null;
				// what shows of it: a framed window's rectangle takes in the resize borders, which are invisible, so a DMD
				// right next to it would count as over it
				if (DwmGetWindowAttribute(_window, ExtendedFrameBounds, out var rect, Marshal.SizeOf<NativeRect>()) != 0
					&& !GetWindowRect(_window, out rect)) return null;
				return new RectInt(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
			} catch (Exception) {
				return null; // off the main thread, where Unity's screen can't be asked: the next restack on it decides
			}
		}

		private static IntPtr Find()
		{
			uint process = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
			var found = IntPtr.Zero;
			var name = new StringBuilder(64);
			EnumWindows((window, _) => {
				GetWindowThreadProcessId(window, out uint owner);
				if (owner != process) return true;
				name.Clear();
				if (GetClassName(window, name, name.Capacity) == 0 || name.ToString() != UnityWindowClass) return true;
				found = window;
				return false;
			}, IntPtr.Zero);
			return found;
		}

		[StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
		private delegate bool EnumWindowsProc(IntPtr window, IntPtr data);
		[DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);
		[DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
		[DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int count);
		[DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
		[DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
		[DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
		[DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
		private const int ExtendedFrameBounds = 9; // DWMWA_EXTENDED_FRAME_BOUNDS
		[DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect rect, int size);
	}
}
