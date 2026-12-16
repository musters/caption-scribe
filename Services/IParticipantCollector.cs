using System.Collections.Generic;
using CaptionScribe.Models;

namespace CaptionScribe.Services
{
    /// <summary>Collects meeting participants (name + avatar) and writes a participants image on demand.</summary>
    public interface IParticipantCollector
    {
        int Count { get; }
        void Start();
        void Stop();
        void Reset();
        IReadOnlyList<Participant> Snapshot();
        void WriteImage(string path, string title, IReadOnlyList<Participant> people, bool overwrite);
    }
}
