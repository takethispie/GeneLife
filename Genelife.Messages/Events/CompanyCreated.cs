namespace Genelife.Messages.Events;

/// <summary>
/// A company comes into being (P1g extends it). Identity and name were already here; what was missing is the
/// cash the company <b>starts</b> with.
///
/// <para>
/// <b>Why the creation fact states an opening balance</b> rather than leaving the balance to the ledger fold:
/// the seeded capital is a ledger leg written <i>before</i> this fact — <c>CompanyRepository.Add</c> opens the
/// account and records the injection, and only then does the caller emit the company's creation — so a fold
/// that only counted ledger legs written after the document existed would come back short by exactly the seed
/// capital every load. Every later change of the balance is a ledger leg (<b>BalanceCents</b> is a fold of
/// them); this one field is the fold's starting point.
/// </para>
/// </summary>
public record CompanyCreated(ulong NetworkId, string Name, long OpeningBalanceCents = 0, long Tick = 0);
