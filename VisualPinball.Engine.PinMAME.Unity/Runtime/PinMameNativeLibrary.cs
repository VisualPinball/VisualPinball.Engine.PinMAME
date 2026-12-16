// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.

using System;
using System.IO;
using System.Linq;
using NLog;
using PinMame;
using Logger = NLog.Logger;

namespace VisualPinball.Engine.PinMAME
{
	public enum PinMameBackend
	{
		/// <summary>VPE's PinMAME, or VPMU for ROMs that PinMAME doesn't know.</summary>
		Auto,
		PinMame,
		Vpmu
	}

	/// <summary>
	/// Chooses the native library that runs a game: the PinMAME that comes with VPE, or VPMU, a
	/// derivative with the same API that runs newer machines. VPMU isn't part of VPE, the user
	/// installs it. These are settings of the machine and never come from a table, because a table
	/// must not be able to name a library to load.
	/// </summary>
	public static class PinMameNativeLibrary
	{
		private const string VpmuFileName =
			#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
			"vpmu64.dll";
			#elif UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
			"libvpmu.dylib";
			#else
			"libvpmu.so";
			#endif

		private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

		public static PinMameBackend Backend { get; set; } = PinMameBackend.Auto;

		/// <summary>
		/// Path of the VPMU library. When null, the VPE_VPMU_LIBRARY environment variable is used,
		/// then the VPMU plugin of an installed Visual Pinball.
		/// </summary>
		public static string VpmuPath { get; set; }

		/// <summary>The VPMU library that would be used, or null if there is none.</summary>
		public static string FindVpmu()
		{
			var path = !string.IsNullOrWhiteSpace(VpmuPath) ? VpmuPath : Environment.GetEnvironmentVariable("VPE_VPMU_LIBRARY");
			if (!string.IsNullOrWhiteSpace(path)) {
				return File.Exists(path) ? path : null;
			}
			try {
				var visualPinball = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VPinballX");
				return !Directory.Exists(visualPinball) ? null : Directory.GetDirectories(visualPinball)
					.Select(folder => (Version: Version.TryParse(Path.GetFileName(folder), out var version) ? version : new Version(0, 0),
						Library: Path.Combine(folder, "plugins", "vpmu", VpmuFileName)))
					.Where(candidate => File.Exists(candidate.Library))
					.OrderByDescending(candidate => candidate.Version)
					.Select(candidate => candidate.Library)
					.FirstOrDefault();
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				Logger.Debug(e, "[PinMAME] Could not look for VPMU.");
				return null;
			}
		}

		/// <summary>
		/// Loads the library for a ROM. No game may be running.
		/// </summary>
		/// <param name="romId">The ROM about to start</param>
		/// <param name="knows">Whether the library that is loaded at the time of the call knows the ROM</param>
		/// <returns>Whether VPMU runs a ROM that PinMAME doesn't know, i.e. a newer machine.</returns>
		internal static bool Select(string romId, Func<string, bool> knows)
		{
			PinMame.PinMame.UseNativeLibrary(null);
			if (Backend == PinMameBackend.PinMame) {
				return false;
			}

			bool known;
			try {
				known = knows(romId);
			} catch (Exception e) when (e is DllNotFoundException or BadImageFormatException) {
				Logger.Debug(e, "[PinMAME] VPE's PinMAME can't be loaded.");
				known = false;
			}
			if (known && Backend == PinMameBackend.Auto) {
				return false;
			}

			var vpmu = FindVpmu();
			if (vpmu == null) {
				Logger.Warn("[PinMAME] {Reason:l}, but VPMU isn't installed. Set its path, or the VPE_VPMU_LIBRARY environment variable.",
					known ? "VPMU is selected" : $"PinMAME doesn't know ROM {romId}");
				return false;
			}
			PinMame.PinMame.UseNativeLibrary(vpmu);
			Logger.Info("[PinMAME] ROM {Rom} runs on VPMU ({Path:l}).", romId, vpmu);
			return !known;
		}
	}
}
