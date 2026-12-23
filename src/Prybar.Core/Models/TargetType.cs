using System.Text.Json.Serialization;

namespace Prybar.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<TargetType>))]
public enum TargetType
{
    Web,
    Android,
    Desktop,
}
