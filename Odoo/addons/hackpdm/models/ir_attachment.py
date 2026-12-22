from odoo import api, models
from odoo.exceptions import AccessError

from . import hp_guard


def _is_protected_model(res_model):
    return isinstance(res_model, str) and res_model.startswith("hp.")


class IrAttachmentGuard(models.Model):
    _inherit = "ir.attachment"

    def _has_protected_existing_rows(self):
        real_ids = [rid for rid in self.ids if isinstance(rid, int)]
        if not real_ids:
            return False
        self.flush_recordset(["res_model"])
        self.env.cr.execute(
            "SELECT 1 FROM ir_attachment WHERE id = ANY(%s) AND left(res_model, 3) = 'hp.' LIMIT 1",
            (real_ids,),
        )
        return bool(self.env.cr.fetchone())

    @api.model_create_multi
    def create(self, vals_list):
        # Odoo's Binary.create / Binary.write and HackPDM's upload/cleanup helpers run with sudo()
        # (env.su == True). Note: Binary.write does NOT set binary_field_real_user, so check env.su.
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            default_res_model = self.env.context.get("default_res_model")
            if _is_protected_model(default_res_model):
                raise AccessError(
                    f"Non-administrators cannot create attachments for model '{default_res_model}'."
                )
            for vals in vals_list:
                if not isinstance(vals, dict):
                    continue
                res_model = vals.get("res_model", default_res_model)
                if _is_protected_model(res_model):
                    raise AccessError(
                        f"Non-administrators cannot create attachments for model '{res_model}'."
                    )
        records = super().create(vals_list)
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if any(_is_protected_model(rec.res_model) for rec in records):
                raise AccessError(
                    "Non-administrators cannot create attachments for HackPDM models."
                )
        return records

    def write(self, vals):
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if isinstance(vals, dict) and _is_protected_model(vals.get("res_model")):
                raise AccessError(
                    f"Non-administrators cannot attach records to model '{vals.get('res_model')}'."
                )
            if self._has_protected_existing_rows():
                raise AccessError(
                    "Non-administrators cannot modify attachments belonging to HackPDM models."
                )
        return super().write(vals)

    def unlink(self):
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if self._has_protected_existing_rows():
                raise AccessError(
                    "Non-administrators cannot delete attachments belonging to HackPDM models."
                )
        return super().unlink()

    def copy(self, default=None):
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if self._has_protected_existing_rows():
                raise AccessError(
                    "Non-administrators cannot copy attachments belonging to HackPDM models."
                )
            if isinstance(default, dict) and _is_protected_model(default.get("res_model")):
                raise AccessError(
                    f"Non-administrators cannot copy attachments onto model '{default.get('res_model')}'."
                )
        return super().copy(default=default)
