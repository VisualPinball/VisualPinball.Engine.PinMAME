// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: MIT
// Licensed under MIT. See https://opensource.org/license/mit.

using System;
using UnityEngine;
using VisualPinball.Plugins;
using VisualPinball.Unity;

namespace VisualPinball.Engine.PinMAME
{
	/// <summary>
	/// Tells the numbers PinMAME drives the mappings of a packaged table by where the table names them, as the engine resolves
	/// them when the game runs, such as the flipper coils older tables name <c>c_flipper_lower_right</c>.
	/// </summary>
	internal sealed class PinMamePackageMappingNumberReader : IPackagedMappingNumberReader
	{
		public string ComponentType => "PinMameGamelogicEngine";

		public MappingNumberLookup Read(ReadOnlyMemory<byte> payload)
		{
			// read as the packer wrote it, so the key names are the packer's
			var data = PackageApi.Packer.Unpack<PinMameGamelogicEnginePackable>(payload.ToArray());
			var machineId = data.MachineId ?? string.Empty;
			return (PluginGameOutputKind kind, string id, out int number) => {
				switch (kind) {
					case PluginGameOutputKind.Switch:
						return PinMameLegacyAliasResolver.TryResolveSwitch(machineId, data.RomId, data.GameId, id, out number);
					case PluginGameOutputKind.Coil:
						return PinMameLegacyAliasResolver.TryResolveCoil(machineId, data.RomId, data.GameId, id, out number);
					default:
						number = 0;
						return false;
				}
			};
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register() => PackagedMappingNumberReaders.Register(new PinMamePackageMappingNumberReader());
	}
}
