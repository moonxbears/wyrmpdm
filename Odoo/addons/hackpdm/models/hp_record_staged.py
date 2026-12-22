from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard

# what a regular commit may create (vault data models and dependency links only)
_STAGEABLE = frozenset((
    "hp.directory",
    "hp.entry",
    "hp.version",
    "hp.version.property",
    "hp.version.relationship",
))

class hp_record_staged(models.TransientModel):
    _name = 'hp.record.staged'
    _description = 'PDM staged record'
    _inherit = 'hp.common.model'
    # The maximum number of hours a staged record can be kept in the database before 
    # it is automatically deleted. This is to prevent the database from being filled with stale records.
    _transient_max_hours = 24.0
    
    committing_id = fields.Many2one(
        comodel_name="hp.pdm.commit",
        required=True,
        string="associated commit",
    )
    target_model = fields.Char(
        required=True,
        string="Name of the record model"
    )
    target_id = fields.Integer(
        string="Id of the record",
        readonly=True,
        copy=False,
    )
    payload = fields.Json(
        required=True,
    )
    

    
    @api.model_create_multi
    def create(self, vals_list):
        """Stages rows for a commit; a regular user may stage only into their own commit.

        A commit runs with its creator's rights, so rows planted in another user's commit would be
        created as that user. Only the vault's models can be staged.

        Args:
            vals_list (list[dict]): One dict per row: committing_id (int, the hp.pdm.commit),
                target_model (str), payload (dict, the record's field values), and commit_id.

        Returns:
            hp.record.staged: The new rows.

        Raises:
            UserError: The commit does not exist, or target_model is not a vault model.
            AccessError: The commit belongs to another user.
        """
        is_admin = hp_guard.is_pdm_admin(self.env)
        if not is_admin:
            self._reject_default_context(("target_id", "commit_id"))
            raw_commit_ids = {
                cid
                for vals in vals_list
                if isinstance(vals, dict)
                for cid in (vals.get("committing_id"), vals.get("commit_id"))
                if isinstance(cid, int) and not isinstance(cid, bool) and cid > 0
            }
            if raw_commit_ids:
                self._lock_commits_share(sorted(raw_commit_ids))
            for vals in vals_list:
                if not isinstance(vals, dict):
                    raise UserError("Staged record payload must be a dictionary.")
                if "target_id" in vals:
                    raise AccessError("Non-administrators cannot set target_id on staged records.")
                committing_id = vals.get("committing_id")
                self._check_own_commit(committing_id, lock=False)
                if "commit_id" in vals:
                    if vals["commit_id"] in (False, None):
                        raise AccessError("Staged record commit_id must match committing_id.")
                    self._check_own_commit(vals["commit_id"], lock=False)
                    if vals["commit_id"] != committing_id:
                        raise AccessError("Staged record commit_id must match committing_id.")
                target_model = vals.get("target_model")
                if not isinstance(target_model, str) or target_model not in _STAGEABLE:
                    raise UserError(f"A commit cannot create {target_model!r} records.")
                if not isinstance(vals.get("payload"), dict):
                    raise UserError("Staged record payload must be a dictionary.")
        records = super().create(vals_list)
        if not is_admin:
            for rec in records:
                if rec.target_id:
                    raise AccessError("Non-administrators cannot set target_id on staged records.")
                if rec.commit_id and rec.commit_id.id != rec.committing_id.id:
                    raise AccessError("Staged record commit_id must match committing_id.")
        return records

    def write(self, vals):
        """Changes staged rows; a regular user may change only rows of their own uncommitted commit.

        Args:
            vals (dict): Field values to write (payload, ...). Moving rows to another
                commit (committing_id) is allowed only into one of the caller's own uncommitted commits.

        Returns:
            bool: True.

        Raises:
            UserError: A commit does not exist or is already committed, or target_model is not a vault model.
            AccessError: A row's commit, or the new commit, belongs to another user, or target_id/commit_id is invalid.
        """
        if not hp_guard.is_pdm_admin(self.env):
            if not isinstance(vals, dict):
                raise UserError("Staged record payload must be a dictionary.")
            if "target_id" in vals:
                raise AccessError("Non-administrators cannot modify target_id on staged records.")
            commit_ids = {rec.committing_id.id for rec in self if rec.committing_id}
            for key in ("committing_id", "commit_id"):
                cid = vals.get(key)
                if isinstance(cid, int) and not isinstance(cid, bool) and cid > 0:
                    commit_ids.add(cid)
            if commit_ids:
                self._lock_commits_share(sorted(commit_ids))
            for rec in self:
                self._check_own_commit(rec.committing_id.id, lock=False)
            if "committing_id" in vals:
                self._check_own_commit(vals["committing_id"], lock=False)
            if "commit_id" in vals:
                if vals["commit_id"] in (False, None):
                    for rec in self:
                        if rec.committing_id:
                            raise AccessError("Staged record commit_id must match committing_id.")
                else:
                    self._check_own_commit(vals["commit_id"], lock=False)
                    for rec in self:
                        eff_committing = vals.get("committing_id", rec.committing_id.id)
                        if vals["commit_id"] != eff_committing:
                            raise AccessError("Staged record commit_id must match committing_id.")
            elif "committing_id" in vals:
                for rec in self:
                    if rec.commit_id and rec.commit_id.id != vals["committing_id"]:
                        raise AccessError("Staged record commit_id must match committing_id.")
            if "target_model" in vals:
                target_model = vals["target_model"]
                if not isinstance(target_model, str) or target_model not in _STAGEABLE:
                    raise UserError(f"A commit cannot create {target_model!r} records.")
            if "payload" in vals and not isinstance(vals["payload"], dict):
                raise UserError("Staged record payload must be a dictionary.")
        return super().write(vals)

    def _lock_commits_share(self, commit_ids):
        if not commit_ids:
            return
        self.env["hp.pdm.commit"].flush_model(["committed"])
        self.env.cr.execute(
            "SELECT id FROM hp_pdm_commit WHERE id = ANY(%s) ORDER BY id FOR SHARE",
            (sorted(set(commit_ids)),),
        )
        self.env["hp.pdm.commit"].browse(commit_ids).invalidate_recordset(["committed"])

    def _check_own_commit(self, commit_id, *, lock=True):
        """A commit runs with its creator's rights: rows staged into another user's commit would
        be created as that user, and committed batches cannot be altered."""
        if not commit_id or not isinstance(commit_id, int) or isinstance(commit_id, bool) or commit_id <= 0:
            raise UserError(f"Commit {commit_id!r} does not exist.")
        if lock:
            self._lock_commits_share([commit_id])
        commit = self.env["hp.pdm.commit"].browse(commit_id).exists()
        if not commit:
            raise UserError(f"Commit {commit_id} does not exist.")
        if commit.create_uid.id != self.env.uid:
            raise AccessError(f"Commit {commit.id} belongs to another user.")
        if commit.committed:
            raise UserError(f"Commit {commit.id} is already committed.")
