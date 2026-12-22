from odoo import api, models
from odoo.exceptions import AccessError, UserError
from odoo.osv import expression

from . import hp_guard


_SAFE_RES_USERS_EXPORT_FIELDS = (hp_guard._SAFE_RES_USERS_TRAVERSAL_FIELDS - {"id"}) | {".id"}


class ResUsersDomainGuard(models.Model):
    _inherit = "res.users"

    def _check_export_fields(self, fields, *, pre_split=False):
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if any(uid != self.env.uid for uid in self.ids):
                if not fields:
                    raise AccessError("Access denied to unrestricted fields on 'res.users'.")
                if not isinstance(fields, (list, tuple)):
                    raise UserError(f"fields must be a list of field names, got {fields!r}.")
                for item in fields:
                    if pre_split and isinstance(item, (list, tuple)):
                        if len(item) != 1 or not isinstance(item[0], str) or not item[0].strip():
                            raise AccessError(f"Access denied to user field {item!r} on 'res.users'.")
                        path = models.fix_import_export_id_paths(item[0])
                    else:
                        if not isinstance(item, str) or not item.strip():
                            raise AccessError(f"Access denied to user field {item!r} on 'res.users'.")
                        path = models.fix_import_export_id_paths(item)
                    if len(path) != 1 or path[0] not in _SAFE_RES_USERS_EXPORT_FIELDS:
                        raise AccessError(f"Access denied to user field {item!r} on 'res.users'.")

    def read(self, fields=None, load="_classic_read"):
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if any(uid != self.env.uid for uid in self.ids):
                if not fields:
                    raise AccessError("Access denied to unrestricted fields on 'res.users'.")
                if not isinstance(fields, (list, tuple, set)):
                    raise UserError(f"fields must be a list of field names, got {fields!r}.")
                for f in fields:
                    if not isinstance(f, str) or f not in hp_guard._SAFE_RES_USERS_TRAVERSAL_FIELDS:
                        raise AccessError(f"Access denied to user field '{f}' on 'res.users'.")
        return super().read(fields=fields, load=load)

    def export_data(self, fields_to_export):
        self._check_export_fields(fields_to_export, pre_split=False)
        return super().export_data(fields_to_export)

    def _export_rows(self, fields, *, _is_toplevel_call=True):
        self._check_export_fields(fields, pre_split=True)
        return super()._export_rows(fields, _is_toplevel_call=_is_toplevel_call)

    @api.model
    def _search(self, args, offset=0, limit=None, order=None, count=False, access_rights_uid=None):
        hp_guard.check_domain(self, args)
        hp_guard.check_order_spec(self, order)
        return super()._search(
            args, offset=offset, limit=limit, order=order,
            count=count, access_rights_uid=access_rights_uid,
        )

    @api.model
    def read_group(self, domain, fields, groupby, offset=0, limit=None, orderby=False, lazy=True):
        hp_guard.check_domain(self, domain)
        hp_guard.check_read_group_args(self, fields, groupby, orderby=orderby)
        return super().read_group(
            domain, fields, groupby, offset=offset, limit=limit, orderby=orderby, lazy=lazy,
        )

    @api.model
    def _read_group_raw(self, domain, fields, groupby, offset=0, limit=None, orderby=False, lazy=True):
        hp_guard.check_domain(self, domain)
        hp_guard.check_read_group_args(self, fields, groupby, orderby=orderby)
        return super()._read_group_raw(
            domain, fields, groupby, offset=offset, limit=limit, orderby=orderby, lazy=lazy,
        )

    @api.model
    def _name_search(self, name="", args=None, operator="ilike", limit=100, name_get_uid=None):
        hp_guard.check_domain(self, args)
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if operator == "ilike" and not (name or "").strip():
                domain = []
            else:
                domain = [("name", operator, name)]
            if args:
                domain = expression.AND([domain, list(args)])
            return self._search(domain, limit=limit, access_rights_uid=name_get_uid)
        return super()._name_search(
            name=name, args=args, operator=operator, limit=limit, name_get_uid=name_get_uid,
        )
