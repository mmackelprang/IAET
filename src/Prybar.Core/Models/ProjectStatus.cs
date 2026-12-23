using System.Text.Json.Serialization;

namespace Prybar.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ProjectStatus>))]
public enum ProjectStatus
{
    New,
    Investigating,
    Complete,
    Archived,
}
