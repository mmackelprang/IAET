using Prybar.Core.Models;

namespace Prybar.ProtocolAnalysis;

public interface IStreamAnalyzer
{
    bool CanAnalyze(StreamProtocol protocol);
    StreamAnalysis Analyze(CapturedStream stream);
}
