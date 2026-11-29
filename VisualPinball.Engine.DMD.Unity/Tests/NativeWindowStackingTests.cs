// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
// SPDX-License-Identifier: MIT
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace VisualPinball.Engine.DMD.Tests
{
	public sealed class NativeWindowStackingTests
	{
		private static readonly RectInt Player = new(0, 0, 1920, 1080);

		private static bool OnTop(bool stayOnTop, RectInt window, RectInt? player)
		{
			var type = typeof(VisualPinball.Engine.DMD.Unity.DmdBridgeSettings).Assembly.GetType("VisualPinball.Engine.DMD.Unity.PlayerWindow", true);
			var method = type.GetMethod("OnTop", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(bool), typeof(RectInt), typeof(RectInt?) }, null);
			return (bool)method.Invoke(null, new object[] { stayOnTop, window, player });
		}

		[Test]
		public void ADmdOverThePlayersWindowStaysOnTopWithoutTheSetting()
		{
			Assert.That(OnTop(false, new RectInt(700, 40, 512, 128), Player), Is.True, "over the playfield");
			Assert.That(OnTop(false, new RectInt(1800, 1000, 512, 128), Player), Is.True, "partly over it");
		}

		[Test]
		public void ADmdElsewhereKeepsTheSetting()
		{
			Assert.That(OnTop(false, new RectInt(1920, 0, 512, 128), Player), Is.False, "on the next monitor, edge to edge");
			Assert.That(OnTop(true, new RectInt(1920, 0, 512, 128), Player), Is.True);
			// no player window to go by: in the editor, minimized, or in exclusive fullscreen
			Assert.That(OnTop(false, new RectInt(700, 40, 512, 128), null), Is.False);
			Assert.That(OnTop(true, new RectInt(700, 40, 512, 128), null), Is.True);
		}
	}
}
