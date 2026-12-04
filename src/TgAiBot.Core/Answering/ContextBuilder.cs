using TgAiBot.Core.Configuration;
using TgAiBot.Core.KnowledgeBase;

namespace TgAiBot.Core.Answering;

/// <summary>
/// Picks the fragments for the prompt: the best fragments of every relevant question part in turn
/// (so each part is represented), without duplicates, within MaxChunks and MaxContextChars. Numbered from 1.
/// </summary>
public static class ContextBuilder
{
    public static IReadOnlyList<ContextFragment> Build(IReadOnlyList<RetrievalResult> parts, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(options);
        var queues = parts.Where(p => p.IsRelevant).Select(p => new Queue<ScoredChunk>(p.Chunks)).ToList();
        var result = new List<ContextFragment>();
        var seen = new HashSet<int>();
        var totalChars = 0;
        var progress = true;
        while (progress && result.Count < options.MaxChunks)
        {
            progress = false;
            foreach (var queue in queues)
            {
                while (queue.Count > 0 && result.Count < options.MaxChunks)
                {
                    var chunk = queue.Dequeue().Chunk;
                    if (!seen.Add(chunk.Id))
                    {
                        continue;
                    }

                    if (result.Count > 0 && totalChars + chunk.Text.Length > options.MaxContextChars)
                    {
                        break;
                    }

                    totalChars += chunk.Text.Length;
                    result.Add(new ContextFragment(result.Count + 1, chunk));
                    progress = true;
                    break;
                }
            }
        }

        return result;
    }
}
