using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.VRage.Library.Reflection;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Library.Serialization.Binary;
using Keen.VRage.Library.Serialization.Generic;
using Keen.VRage.Library.Serialization.Json;
using Keen.VRage.Library.Serialization.Migrations;

namespace SE2CoopMod;

internal sealed class FixedChildRefSerializer : IJsonSerializer<ProjectionSourceComponent.ChildRef>, IJsonSerializer, ISerializer, ISerializer<ProjectionSourceComponent.ChildRef>, IBinarySerializer<ProjectionSourceComponent.ChildRef>, IBinarySerializer, IGenericObjectSerializer<ProjectionSourceComponent.ChildRef>, IGenericObjectSerializer
{
	public static readonly FixedChildRefSerializer Instance = new FixedChildRefSerializer();

	private static readonly ProjectionSourceComponent.ChildRef.Serializer Fallback = ProjectionSourceComponent.ChildRef.Serializer.Instance;

	public ImmutableArray<BundleInfo> Bundles => Fallback.Bundles;

	public SerializableTypeFlags Flags => SerializableTypeFlags.ValueType;

	public IMigrations TypeVersionInfo => Fallback.TypeVersionInfo;

	public ImmutableArray<MigrationInfo> GetMigrations()
	{
		return Fallback.GetMigrations();
	}

	public SerializationSchema GetSchema(Version version)
	{
		return Fallback.GetSchema(version);
	}

	public void Serialize(ref BinarySerializationContext destination, in ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		int num = ValidateDepth(value.Depth, "binary serialize");
		destination.Writer.WriteByte((byte)num);
		for (int i = 0; i < num; i++)
		{
			destination.Writer.WriteInt32(value[i]);
		}
	}

	public void Serialize(ref BinarySerializationContext destination, object? value, SerializerFlags flags = SerializerFlags.None)
	{
		if (value is ProjectionSourceComponent.ChildRef value2)
		{
			Serialize(ref destination, in value2, flags);
		}
		else
		{
			Serialize(ref destination, default(ProjectionSourceComponent.ChildRef), flags);
		}
	}

	public void DeserializeInto(ref BinaryDeserializationContext source, ref ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		int num = ValidateDepth(source.Reader.Read<byte>(), "binary deserialize");
		if (num == 0)
		{
			value = default(ProjectionSourceComponent.ChildRef);
			return;
		}
		Span<int> span = stackalloc int[num];
		for (int i = 0; i < num; i++)
		{
			span[i] = source.Reader.ReadInt32();
		}
		value = new ProjectionSourceComponent.ChildRef(span);
	}

	public void DeserializeInto(ref BinaryDeserializationContext source, ref object? value, SerializerFlags flags = SerializerFlags.None)
	{
		ProjectionSourceComponent.ChildRef value2 = ((value is ProjectionSourceComponent.ChildRef childRef) ? childRef : default(ProjectionSourceComponent.ChildRef));
		DeserializeInto(ref source, ref value2, flags);
		value = value2;
	}

	public void DeserializeIntoSlow(ref BinaryDeserializationContext source, ref ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		DeserializeInto(ref source, ref value, flags);
	}

	public void DeserializeIntoSlow(ref BinaryDeserializationContext source, ref object? value, SerializerFlags flags = SerializerFlags.None)
	{
		DeserializeInto(ref source, ref value, flags);
	}

	public ProjectionSourceComponent.ChildRef Deserialize(ref BinaryDeserializationContext source, SerializerFlags flags = SerializerFlags.None)
	{
		ProjectionSourceComponent.ChildRef value = default(ProjectionSourceComponent.ChildRef);
		DeserializeInto(ref source, ref value, flags);
		return value;
	}

	public void Serialize(ref JsonSerializationContext destination, in ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		destination.Writer.WriteStartObject();
		int num = ValidateDepth(value.Depth, "JSON serialize");
		destination.Writer.WriteNumber("Depth", num);
		for (int i = 0; i < num; i++)
		{
			destination.Writer.WriteNumber($"H{i}", value[i]);
		}
		destination.Writer.WriteEndObject();
	}

	public void Serialize(ref JsonSerializationContext destination, object? value, SerializerFlags flags = SerializerFlags.None)
	{
		Serialize(ref destination, (value is ProjectionSourceComponent.ChildRef childRef) ? childRef : default(ProjectionSourceComponent.ChildRef), flags);
	}

	public void DeserializeInto(ref JsonDeserializationContext source, ref ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		int num = 0;
		bool hasDepth = false;
		Span<int> span = stackalloc int[3];
		Span<bool> seenIndices = stackalloc bool[3];
		source.AssertTokenAndRead(JsonTokenType.StartObject);
		while (source.Reader.TokenType == JsonTokenType.PropertyName)
		{
			string? text = source.Reader.GetString();
			source.Reader.Read();
			switch (text)
			{
			case "Depth":
				if (hasDepth)
					throw new SerializationException("Duplicate 'Depth' property in ChildRef JSON payload.");
				hasDepth = true;
				num = ValidateDepth(source.Reader.GetInt32(), "JSON deserialize");
				source.Reader.Read();
				break;
			case "H0":
				if (seenIndices[0])
					throw new SerializationException("Duplicate 'H0' property in ChildRef JSON payload.");
				seenIndices[0] = true;
				span[0] = source.Reader.GetInt32();
				source.Reader.Read();
				break;
			case "H1":
				if (seenIndices[1])
					throw new SerializationException("Duplicate 'H1' property in ChildRef JSON payload.");
				seenIndices[1] = true;
				span[1] = source.Reader.GetInt32();
				source.Reader.Read();
				break;
			case "H2":
				if (seenIndices[2])
					throw new SerializationException("Duplicate 'H2' property in ChildRef JSON payload.");
				seenIndices[2] = true;
				span[2] = source.Reader.GetInt32();
				source.Reader.Read();
				break;
			default:
				throw new SerializationException($"Unexpected property '{text}' in ChildRef JSON payload.");
			}
		}
		source.AssertTokenAndRead(JsonTokenType.EndObject);
		if (!hasDepth)
			throw new SerializationException("Missing 'Depth' property in ChildRef JSON payload.");
		for (int i = 0; i < num; i++)
		{
			if (!seenIndices[i])
				throw new SerializationException($"Missing 'H{i}' property for ChildRef depth {num} in JSON payload.");
		}
		for (int i = num; i < 3; i++)
		{
			if (seenIndices[i])
				throw new SerializationException($"Out-of-bounds 'H{i}' property for ChildRef depth {num} in JSON payload.");
		}
		value = ((num == 0) ? default(ProjectionSourceComponent.ChildRef) : new ProjectionSourceComponent.ChildRef(span.Slice(0, num)));
	}

	private static int ValidateDepth(int depth, string context)
	{
		if (depth < 0 || depth > 3)
			throw new SerializationException($"Invalid ChildRef depth {depth} during {context} (valid range: 0..3).");
		return depth;
	}

	public void DeserializeInto(ref JsonDeserializationContext source, ref object? value, SerializerFlags flags = SerializerFlags.None)
	{
		ProjectionSourceComponent.ChildRef value2 = ((value is ProjectionSourceComponent.ChildRef childRef) ? childRef : default(ProjectionSourceComponent.ChildRef));
		DeserializeInto(ref source, ref value2, flags);
		value = value2;
	}

	public ProjectionSourceComponent.ChildRef Deserialize(ref JsonDeserializationContext source, SerializerFlags flags = SerializerFlags.None)
	{
		ProjectionSourceComponent.ChildRef value = default(ProjectionSourceComponent.ChildRef);
		DeserializeInto(ref source, ref value, flags);
		return value;
	}

	public void DeserializeInto(ref GenericObjectDeserializationContext source, ref ProjectionSourceComponent.ChildRef value, SerializerFlags flags)
	{
		if (source.Object is ProjectionSourceComponent.ChildRef childRef)
		{
			value = childRef;
		}
		else
		{
			Fallback.DeserializeInto(ref source, ref value, flags);
		}
	}

	public void DeserializeInto(ref GenericObjectDeserializationContext source, ref object? value, SerializerFlags flags)
	{
		if (source.Object is ProjectionSourceComponent.ChildRef childRef)
		{
			value = childRef;
		}
		else
		{
			Fallback.DeserializeInto(ref source, ref value, flags);
		}
	}

	public ProjectionSourceComponent.ChildRef Deserialize(ref GenericObjectDeserializationContext source, SerializerFlags flags)
	{
		ProjectionSourceComponent.ChildRef value = default(ProjectionSourceComponent.ChildRef);
		DeserializeInto(ref source, ref value, flags);
		return value;
	}

	public static bool Register(Action<string> log)
	{
		try
		{
			Type typeFromHandle = typeof(ProjectionSourceComponent.ChildRef);
			Type typeFromHandle2 = typeof(SerializationHelper);
			if (typeFromHandle2.GetField("_cachedDeclaredSerializers", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) is Dictionary<Type, ISerializer> dictionary)
			{
				lock (dictionary)
				{
					dictionary[typeFromHandle] = Instance;
				}
			}
			else
			{
				log("Warning: SerializationHelper._cachedDeclaredSerializers not found.");
			}
			if (typeFromHandle2.GetField("_cachedSerializers", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) is ConcurrentDictionary<(Type, bool, bool), ISerializer> concurrentDictionary)
			{
				concurrentDictionary[(typeFromHandle, false, false)] = Instance;
				concurrentDictionary[(typeFromHandle, false, true)] = Instance;
				concurrentDictionary[(typeFromHandle, true, false)] = Instance;
				concurrentDictionary[(typeFromHandle, true, true)] = Instance;
			}
			else
			{
				log("Warning: SerializationHelper._cachedSerializers not found.");
			}
			ISerializer<ProjectionSourceComponent.ChildRef> serializer;
			bool flag = SerializationHelper.TryGetSerializer(polymorphic: false, reference: false, out serializer) && serializer == Instance;
			log($"FixedChildRefSerializer registered (verified={flag}) — fixes multi-block/projection client crash!");
			return flag;
		}
		catch (Exception value)
		{
			log($"Error registering FixedChildRefSerializer: {value}");
			return false;
		}
	}

	void IJsonSerializer<ProjectionSourceComponent.ChildRef>.Serialize(ref JsonSerializationContext destination, in ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		Serialize(ref destination, in value, flags);
	}

	void IBinarySerializer<ProjectionSourceComponent.ChildRef>.Serialize(ref BinarySerializationContext destination, in ProjectionSourceComponent.ChildRef value, SerializerFlags flags = SerializerFlags.None)
	{
		Serialize(ref destination, in value, flags);
	}
}
