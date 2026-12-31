using CIM.Infrastructure;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    public async Task<(Version Version, Uri Download)?> CheckUpdateAsync(Version installed, CancellationToken token)
    {
        var update = await new UpdateClient().CheckAsync(installed, token).ConfigureAwait(false);
        return update == null ? null : (update.Version, update.AndroidDownload);
    }
}
