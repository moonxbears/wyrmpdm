using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

public sealed class HpEntry : HpRecord<HpEntry>, IOdooModel<HpEntry>
{
	public static string ModelName => "hp.entry";
	public static OdooFieldMap<HpEntry> FieldMap { get; } = new(
		OdooField<HpEntry>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpEntry>.String( nameof( windows_complete_name ), static ( r, v ) => r.windows_complete_name = v, static r => r.windows_complete_name ),
		OdooField<HpEntry>.DateTime( nameof( checkout_date ), static ( r, v ) => r.checkout_date = v, static r => r.checkout_date ),
		OdooField<HpEntry>.Bool( nameof( deleted ), static ( r, v ) => r.deleted = v, static r => r.deleted ),
		OdooField<HpEntry>.Bool( nameof( is_checked_out ), static ( r, v ) => r.is_checked_out = v, static r => r.is_checked_out ),
		OdooField<HpEntry>.Many2One( nameof( latest_version_id ), static ( r, v ) => r.latest_version_id = v, static r => r.latest_version_id ),
		OdooField<HpEntry>.Many2One( nameof( dir_id ), static ( r, v ) => r.dir_id = v, static r => r.dir_id ),
		OdooField<HpEntry>.Many2One( nameof( type_id ), static ( r, v ) => r.type_id = v, static r => r.type_id ),
		OdooField<HpEntry>.Many2One( nameof( checkout_user ), static ( r, v ) => r.checkout_user = v, static r => r.checkout_user ),
		OdooField<HpEntry>.Many2One( nameof( checkout_node ), static ( r, v ) => r.checkout_node = v, static r => r.checkout_node ),
		OdooField<HpEntry>.Many2One( nameof( cat_id ), static ( r, v ) => r.cat_id = v, static r => r.cat_id ) );

	public EntryReturnType returnType { get; set; }

	public string? name { get; set; }
	public string? windows_complete_name { get; set; }
	public DateTime? checkout_date { get; set; }
	public bool? deleted { get; set; }
	public bool? is_checked_out { get; set; }
	public Many2One? latest_version_id { get; set; }
	public Many2One? dir_id { get; set; }
	public Many2One? type_id { get; set; }
	public Many2One? checkout_user { get; set; }
	public Many2One? checkout_node { get; set; }
	public Many2One? cat_id { get; set; }

	public bool CanCheckOut() => ( checkout_user?.id is null or 0 ) && deleted is not true;

	public bool IsCheckedOutByUser( int? userId = null )
	{
		int effectiveUser = userId ?? OdooDefaults.Instance.OdooId;
		return effectiveUser > 0 && checkout_user?.id is int holder && holder == effectiveUser;
	}

	public bool IsCheckedOutByUserOnOtherNode( int? userId = null, int? nodeId = null )
	{
		if( !IsCheckedOutByUser( userId ) )
			return false;
		int? myNodeId = nodeId ?? OdooDefaults.Instance.Lookups.MyNode?.id;
		int? heldNodeId = checkout_node?.id;
		return heldNodeId is > 0 && myNodeId is > 0 && heldNodeId != myNodeId;
	}

	public bool CanUnCheckOut( int? userId = null )
		=> CanUnCheckOut( userId, nodeId: null, forceOtherMachine: false );

	public bool CanUnCheckOut( int? userId, int? nodeId, bool forceOtherMachine = false )
		=> IsCheckedOutByUser( userId )
			&& ( forceOtherMachine || !IsCheckedOutByUserOnOtherNode( userId, nodeId ) );

	public override string ToString() => name ?? "";
}
