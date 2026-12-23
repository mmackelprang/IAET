using Prybar.Core.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Prybar.Explorer.Pages;

/// <summary>Page model for the endpoint detail view showing requests and inferred schema.</summary>
public sealed class EndpointModel : PageModel
{
    private readonly RedactedCatalog _catalog;

    /// <summary>Gets the capture session info.</summary>
    public CaptureSessionInfo? Session { get; private set; }

    /// <summary>Gets the endpoint signature string (URL-decoded).</summary>
    public string Sig { get; private set; } = string.Empty;

    /// <summary>Gets the requests for this endpoint.</summary>
    public IReadOnlyList<CapturedRequest> Requests { get; private set; } = [];

    /// <summary>Gets the inferred schema result, or null if none available.</summary>
    public SchemaResult? Schema { get; private set; }

    /// <summary>Initializes a new instance of <see cref="EndpointModel"/>.</summary>
    public EndpointModel(RedactedCatalog catalog)
    {
        _catalog = catalog;
    }

    /// <summary>Handles GET requests.</summary>
    public async Task<IActionResult> OnGetAsync(Guid id, string sig, CancellationToken ct)
    {
        var sessions = await _catalog.ListSessionsAsync(ct).ConfigureAwait(false);
        Session = sessions.FirstOrDefault(s => s.Id == id);
        if (Session is null) return NotFound();

        var signature = EndpointSignature.Read(HttpContext, sig, segment: 2);
        Sig = await _catalog.RedactSignatureAsync(id, signature, ct).ConfigureAwait(false);
        Requests = (await _catalog.GetRequestsAsync(id, signature, ct).ConfigureAwait(false))
            .OrderByDescending(r => r.Timestamp)
            .ToList();
        Schema = await _catalog.InferSchemaAsync(id, signature, ct).ConfigureAwait(false);

        return Page();
    }
}
