using System.Diagnostics.CodeAnalysis;

namespace HackPDM.Core.SolidWorks;

/// <summary>Holds the process-wide SolidWorks file reader.</summary>
public class SolidWorksUtil
{
	private static readonly Lock Gate = new();
	private static ISwDocumentReader? _docMgr;

	/// <summary>
	/// Managed <see cref="SwFileReader"/> that reads SolidWorks references, custom properties,
	/// and previews directly from the container on every OS without COM dependencies.
	/// Can be replaced explicitly (for example in tests).
	/// </summary>
	[AllowNull]
	public static ISwDocumentReader DocMgr
	{
		get
		{
			lock( Gate )
				return _docMgr ??= new SwFileReader();
		}
		set
		{
			lock( Gate )
				_docMgr = value;
		}
	}

	/// <summary>Clears the cached reader so the next access to <see cref="DocMgr"/> creates a fresh <see cref="SwFileReader"/>.</summary>
	public static void Reset()
	{
		lock( Gate )
			_docMgr = null;
	}
}
