using Prybar.Core.Models;

namespace Prybar.Core.Abstractions;

public interface IApiAdapter
{
    string TargetName { get; }
    bool CanHandle(CapturedRequest request);
    EndpointDescriptor Describe(CapturedRequest request);
}
