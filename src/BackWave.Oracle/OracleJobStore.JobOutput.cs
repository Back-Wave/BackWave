using BackWave.Storage;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore : IJobOutputBatchStore
{
    /// <inheritdoc/>
    public async ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = JobOutputBatch.ValidatedDistinctIds(jobIds, Bounds);
        var outputs = new Dictionary<Guid, ReadOnlyMemory<byte>>(ids.Length);
        if (ids.Length == 0)
        {
            return outputs;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var slice in ids.Chunk(MaxInListIds))
        {
            await using var command = Cmd(
                $"SELECT job_id, output FROM backwave.jobs WHERE job_id IN ({ParameterList("j", slice.Length)}) AND output IS NOT NULL",
                connection);
            AddIdList(command, "j", slice);

            await using var reader = await ExecuteLobReaderAsync(command, Bounds.MaxOutputBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                outputs[ReadGuid(reader, 0)] = ReadBytes(reader, 1);
            }
        }
        return outputs;
    }
}
