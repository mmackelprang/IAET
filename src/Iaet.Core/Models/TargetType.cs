using System.Text.Json.Serialization;

namespace Iaet.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<TargetType>))]
public enum TargetType
{
    Web,
    Android,
    Desktop,
}
