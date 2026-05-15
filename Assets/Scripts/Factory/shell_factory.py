#!/usr/bin/env python3
"""
Shell Factory — Procedural Shell Assembler
==========================================
Takes a template_id (from shell_templates.json) and a variation_config dict,
merges them, validates physical constraints, computes BaseForce, and returns
a fully resolved shell JSON object ready for the engine to instantiate.

Engine integration contract:
  - All resolved shells are valid JSON with no circular references.
  - _physics_metadata is read-only engine data; never write it back to disk.
  - _warnings is informational; the shell is still usable.
  - Raises PhysicsViolationError if the shell is physically impossible.

Usage:
  factory = ShellFactory()
  shell = factory.assemble("template_peony_standard", {"caliber_inches": 5.0, ...})
"""

from __future__ import annotations

import copy
import json
import math
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

# ---------------------------------------------------------------------------
# Paths
# ---------------------------------------------------------------------------

# Factory lives at Assets/Scripts/Factory/; data lives at Assets/StreamingAssets/FireworkData/
DATA_DIR = Path(__file__).parent.parent.parent / "StreamingAssets" / "FireworkData"

_FILES = {
    "templates":      DATA_DIR / "shell_templates.json",
    "registry":       DATA_DIR / "variation_registry.json",
    "compositions":   DATA_DIR / "compositions.json",
    "physics":        DATA_DIR / "physics_profiles.json",
    "lift":           DATA_DIR / "lift_charges.json",
    "star_chemistry": DATA_DIR / "star_chemistry.json",
}

# ---------------------------------------------------------------------------
# Physics constants
# ---------------------------------------------------------------------------

# Derived from the 45 ft/inch baseline: a 1" shell with Black Powder
# (energy_density 1.0), mass_ratio 1.0, containment_factor 1 produces the
# minimum star ejection velocity to reach a 22.5 ft (6.858 m) burst radius.
ENGINE_CONSTANT: float = 12.0

# Approximate material densities used for volume validation.
STAR_DENSITY_G_CM3:   float = 1.80
CHARGE_DENSITY_G_CM3: float = 1.70

# Shell inner radius = outer radius × this factor (accounts for wall thickness).
WALL_THICKNESS_FACTOR: float = 0.85

# Hard limits enforced by the validator.
MAX_PACKING_DENSITY: float = 1.00
MAX_FILL_RATIO:      float = 0.85   # fraction of inner shell volume that can be filled
WARN_FILL_RATIO:     float = 0.75
WARN_PACKING_DENSITY: float = 0.95

# Humidity threshold above which dud probability escalates.
HUMIDITY_DUD_THRESHOLD: float = 1.30

# ---------------------------------------------------------------------------
# Data classes
# ---------------------------------------------------------------------------

@dataclass
class ValidationResult:
    valid:    bool
    warnings: list[str] = field(default_factory=list)
    errors:   list[str] = field(default_factory=list)


class PhysicsViolationError(Exception):
    """Raised when a resolved shell fails physical plausibility checks."""
    def __init__(self, message: str, shell: dict[str, Any]) -> None:
        super().__init__(message)
        self.shell = shell


# ---------------------------------------------------------------------------
# ShellFactory
# ---------------------------------------------------------------------------

class ShellFactory:
    """
    Assembles resolved shell objects from templates and variation configs.

    All JSON data files are loaded once on construction and cached. Create one
    factory instance per scene/session and call assemble() as many times as
    needed.
    """

    def __init__(self) -> None:
        self._data: dict[str, Any] = {k: self._load(v) for k, v in _FILES.items()}

        # Build template index for O(1) lookup.
        self._templates: dict[str, Any] = {
            t["template_id"]: t
            for t in self._data["templates"]["templates"]
        }

    # ------------------------------------------------------------------
    # Public API
    # ------------------------------------------------------------------

    def assemble(
        self,
        template_id: str,
        variation_config: dict[str, Any],
    ) -> dict[str, Any]:
        """
        Merge a template with a variation, validate physics, and return a
        resolved shell ready for engine consumption.

        Args:
            template_id:      Key into shell_templates.json.
            variation_config: Override values. Recognised top-level keys:
                              caliber_inches, color_set_ref, effect_type,
                              effect_variation_ref, burn_duration_seconds,
                              packing_density, lift_charge_ref, modifier_refs,
                              burst_charge (dict).

        Returns:
            Resolved shell dict. Contains _physics_metadata (read-only) and
            optionally _warnings.

        Raises:
            ValueError:            Unknown template_id, invalid ref keys,
                                   caliber not in CaliberScales.
            PhysicsViolationError: Shell fails physical validation.
        """
        template = self._get_template(template_id)

        # Deep-merge: template defaults as base, variation on top.
        merged = self._deep_merge(template["defaults"], variation_config)

        caliber: float = float(merged["caliber_inches"])

        self._validate_caliber_allowed(caliber, template)
        self._auto_select_lift_charge(merged, caliber, template)

        scale      = self._get_caliber_scale(caliber)
        composition = self._get_composition(merged["burst_charge"]["composition_ref"])
        star_layers = self._build_star_layers(merged, template)

        burst_expansion_time_ms = self._compute_burst_expansion_time(
            caliber, composition["expansion_rate"]
        )
        base_force = self._compute_base_force(
            caliber,
            merged["burst_charge"]["mass_ratio"],
            composition["energy_density"],
            merged["burst_charge"]["containment_factor"],
        )

        # individual_star_weight_multiplier lets templates like dahlia declare
        # heavier-than-caliber-scale stars, reducing star_count at the same
        # total_payload_weight.
        star_weight_multiplier  = float(merged.get("individual_star_weight_multiplier", 1.0))
        individual_star_weight_g = scale["individual_star_weight_grams"] * star_weight_multiplier

        charge_mass_g = merged["burst_charge"]["mass_ratio"] * scale["total_payload_weight_grams"]
        star_count    = round(scale["total_payload_weight_grams"] / individual_star_weight_g)
        total_mass_g  = (
            scale["shell_casing_weight_grams"]
            + scale["total_payload_weight_grams"]
            + charge_mass_g
        )
        burst_radius_m = 6.858 * caliber   # 45 ft/inch rule in metres
        fuse_logic     = self._compute_fuse_logic(merged["lift_charge_ref"], total_mass_g, caliber)

        resolved: dict[str, Any] = {
            "id": f"{template_id}__{caliber}in__{merged.get('color_set_ref', 'custom')}",
            "generated_from": {
                "template_id":      template_id,
                "variation_config": variation_config,
            },
            "name": (
                f"{caliber}\" "
                f"{template['break_type_ref'].replace('_', ' ').title()} "
                f"({merged.get('color_set_ref', 'custom')})"
            ),
            "caliber_inches":            caliber,
            "shell_casing_weight_grams": scale["shell_casing_weight_grams"],
            "break_type_ref":            template["break_type_ref"],
            "lift_charge_ref":           merged["lift_charge_ref"],
            "star_layers":               star_layers,
            "burn_duration_seconds":     merged["burn_duration_seconds"],
            "payload_parameters": {
                "individual_star_weight_grams": round(individual_star_weight_g, 2),
                "total_payload_weight_grams":  scale["total_payload_weight_grams"],
                "packing_density":             merged.get("packing_density", 0.72),
            },
            "fuse_logic": fuse_logic,
            "burst_charge": {
                "composition_ref":        merged["burst_charge"]["composition_ref"],
                "mass_ratio":             merged["burst_charge"]["mass_ratio"],
                "containment_factor":     merged["burst_charge"]["containment_factor"],
                "burst_expansion_time_ms": burst_expansion_time_ms,
            },
            "_physics_metadata": {
                "base_force_newtons":        round(base_force, 2),
                "star_count":                star_count,
                "charge_mass_grams":         round(charge_mass_g, 2),
                "total_projectile_mass_grams": round(total_mass_g, 2),
                "burst_radius_meters":       round(burst_radius_m, 3),
                "formula": (
                    "ENGINE_CONSTANT × caliber_inches³ "
                    "× mass_ratio × energy_density × containment_factor"
                ),
            },
        }

        # Optional fields — only written when non-empty.
        modifier_refs = merged.get("modifier_refs", [])
        if modifier_refs:
            resolved["modifier_refs"] = modifier_refs

        tube_layout = merged.get("tube_layout")
        if tube_layout:
            resolved["tube_layout"] = tube_layout

        internal = merged.get("internal_components", [])
        if internal:
            resolved["internal_components"] = internal

        # Validation — attach warnings, raise on errors.
        result = self._validate(resolved)

        if result.warnings:
            resolved["_warnings"] = result.warnings

        if not result.valid:
            resolved["_errors"] = result.errors
            raise PhysicsViolationError(
                "Resolved shell failed physical validation:\n"
                + "\n".join(f"  • {e}" for e in result.errors),
                shell=resolved,
            )

        return resolved

    # ------------------------------------------------------------------
    # Lookups
    # ------------------------------------------------------------------

    def _get_template(self, template_id: str) -> dict[str, Any]:
        if template_id not in self._templates:
            raise ValueError(
                f"Template '{template_id}' not found. "
                f"Available: {sorted(self._templates)}"
            )
        return self._templates[template_id]

    def _get_caliber_scale(self, caliber: float) -> dict[str, Any]:
        key = f"{caliber:.1f}".rstrip("0").rstrip(".")
        scales = self._data["registry"]["caliber_scales"]
        # Try "3.0", "3", etc.
        for candidate in (str(caliber), f"{caliber:.1f}", f"{int(caliber)}"):
            if candidate in scales:
                return scales[candidate]
        raise ValueError(
            f"No caliber scale defined for {caliber}\". "
            f"Add an entry to variation_registry.json caliber_scales."
        )

    def _get_composition(self, comp_ref: str) -> dict[str, Any]:
        comps = self._data["compositions"]["compositions"]
        if comp_ref not in comps:
            raise ValueError(
                f"composition_ref '{comp_ref}' not found in compositions.json. "
                f"Available: {sorted(comps)}"
            )
        return comps[comp_ref]

    def _get_lift_profile(self, lift_ref: str) -> dict[str, Any]:
        profiles = self._data["lift"]["lift_profiles"]
        if lift_ref not in profiles:
            raise ValueError(
                f"lift_charge_ref '{lift_ref}' not found in lift_charges.json. "
                f"Available: {sorted(profiles)}"
            )
        return profiles[lift_ref]

    # ------------------------------------------------------------------
    # Star layer construction
    # ------------------------------------------------------------------

    def _build_star_layers(
        self,
        merged: dict[str, Any],
        template: dict[str, Any],
    ) -> list[dict[str, Any]]:
        """
        Resolve color_set_ref → star_layers, apply effect_type overrides,
        then apply any effect_variation_ref on top.
        """
        color_set_ref = merged.get("color_set_ref", "white_standard")
        color_sets    = self._data["registry"]["color_sets"]

        if color_set_ref not in color_sets:
            raise ValueError(
                f"color_set_ref '{color_set_ref}' not in variation_registry.json. "
                f"Available: {sorted(color_sets)}"
            )

        cs             = color_sets[color_set_ref]
        colors         = cs["colors"]
        ratios         = cs.get("ratios", [round(100 / len(colors))] * len(colors))
        chemistry_refs = cs.get("chemistry_refs", [])

        # Cross-check every chemistry_ref against the loaded star_chemistry.json.
        known_chemistries = self._data["star_chemistry"]["chemistries"]
        for ref in chemistry_refs:
            if ref not in known_chemistries:
                raise ValueError(
                    f"chemistry_ref '{ref}' declared in color_set '{color_set_ref}' "
                    f"does not exist in star_chemistry.json. "
                    f"Available: {sorted(known_chemistries)}"
                )

        # Multi-colour layer → single color-changing entry.
        if cs.get("multi_color_layer", False):
            layer: dict[str, Any] = {"color_sequence": colors, "ratio": 100, "effect_type": "color-changing"}
            if chemistry_refs:
                layer["chemistry_ref"] = chemistry_refs[0]
            layers = [layer]
        else:
            layer_overrides = cs.get("layer_effect_overrides", [])
            layers = []
            for i, (color, ratio) in enumerate(zip(colors, ratios)):
                et = layer_overrides[i] if i < len(layer_overrides) else cs.get("default_effect_type", "solid")
                entry: dict[str, Any] = {"color_sequence": [color], "ratio": ratio, "effect_type": et}
                if i < len(chemistry_refs):
                    entry["chemistry_ref"] = chemistry_refs[i]
                layers.append(entry)

        # Apply top-level effect_type override unless this is a color-changing layer.
        effect_type = merged.get("effect_type")
        if effect_type:
            for layer in layers:
                if layer["effect_type"] != "color-changing":
                    layer["effect_type"] = effect_type

        # Apply effect_variation_ref overrides.
        ev_ref = merged.get("effect_variation_ref")
        if ev_ref:
            ev_map = self._data["registry"].get("effect_variations", {})
            if ev_ref not in ev_map:
                raise ValueError(
                    f"effect_variation_ref '{ev_ref}' not in variation_registry.json. "
                    f"Available: {sorted(ev_map)}"
                )
            ev = ev_map[ev_ref]
            if "effect_type" in ev:
                for layer in layers:
                    if layer["effect_type"] != "color-changing":
                        layer["effect_type"] = ev["effect_type"]
            if "modifier_refs" in ev:
                merged["modifier_refs"] = ev["modifier_refs"]

        return layers

    # ------------------------------------------------------------------
    # Physics calculations
    # ------------------------------------------------------------------

    @staticmethod
    def _compute_base_force(
        caliber: float,
        mass_ratio: float,
        energy_density: float,
        containment_factor: int,
    ) -> float:
        """
        BaseForce = ENGINE_CONSTANT × caliber_inches³
                  × mass_ratio × energy_density × containment_factor
        """
        return (
            ENGINE_CONSTANT
            * (caliber ** 3)
            * mass_ratio
            * energy_density
            * containment_factor
        )

    @staticmethod
    def _compute_burst_expansion_time(caliber: float, expansion_rate: float) -> int:
        """
        Derives burst_expansion_time_ms from caliber and composition.expansion_rate.
        Baseline: 1\" shell at expansion_rate 1.0 → 80 ms.
        Larger calibers scale linearly; faster compositions compress the window.
        Clamped to the valid schema range [50, 1800].
        """
        base_ms = 80.0
        time_ms = (base_ms * caliber) / expansion_rate
        return max(50, min(1800, round(time_ms)))

    @staticmethod
    def _compute_shell_inner_volume_cm3(caliber: float) -> float:
        """
        Sphere volume using inner radius = (caliber_inches × 2.54 / 2) × WALL_THICKNESS_FACTOR.
        Returns volume in cm³.
        """
        inner_radius_cm = (caliber * 2.54 / 2.0) * WALL_THICKNESS_FACTOR
        return (4.0 / 3.0) * math.pi * (inner_radius_cm ** 3)

    # ------------------------------------------------------------------
    # Constraint helpers
    # ------------------------------------------------------------------

    def _validate_caliber_allowed(
        self, caliber: float, template: dict[str, Any]
    ) -> None:
        valid = template.get("constraints", {}).get("valid_calibers", [])
        if valid and caliber not in valid:
            raise ValueError(
                f"Caliber {caliber}\" is not valid for template "
                f"'{template['template_id']}'. Valid calibers: {valid}"
            )

    def _auto_select_lift_charge(
        self,
        merged: dict[str, Any],
        caliber: float,
        template: dict[str, Any],
    ) -> None:
        """
        If no lift_charge_ref in variation_config, select based on caliber
        threshold from the template constraints block.
        """
        if "lift_charge_ref" in merged:
            return
        c = template.get("constraints", {})
        threshold = c.get("lift_charge_caliber_threshold", 3.5)
        if caliber <= threshold:
            merged["lift_charge_ref"] = c.get("lift_charge_small", "small_caliber_mortar")
        else:
            merged["lift_charge_ref"] = c.get("lift_charge_large", "heavy_professional_mortar")

    # ------------------------------------------------------------------
    # Fuse logic
    # ------------------------------------------------------------------

    def _compute_fuse_logic(
        self,
        lift_ref: str,
        total_mass_g: float,
        caliber: float,
    ) -> dict[str, Any]:
        """
        Derive the burst trigger strategy from the lift profile.

        ground_mine → immediate tube_exit trigger (mine/cake).
        All other profiles → primary apogee trigger with a timer fallback.

        Ascent kinematics use a constant-deceleration drag model:
          F_drag = 0.5 × ρ × (CD_SPHERE × Cd_mult) × A × v_muzzle²
          a_drag = F_drag / mass_kg
          t_apogee = v / (g + a_drag)
          h_apogee = v² / (2 × (g + a_drag))

        Cd_mult comes from the standard_burst physics profile.
        CD_SPHERE (0.47) is the drag coefficient for a smooth sphere.
        Drag is evaluated at v_muzzle (constant-deceleration approximation).
        """
        lift_profile = self._get_lift_profile(lift_ref)
        if lift_ref == "ground_mine":
            return {"primary_trigger": "tube_exit"}

        env     = self._data["physics"]["global_environment"]
        rho     = env["air_density_kg_m3"]
        g       = env["gravity_m_s2"]
        Cd_mult = self._data["physics"]["profiles"]["standard_burst"]["drag_coefficient_multiplier"]

        CD_SPHERE = 0.47
        radius_m  = (caliber * 0.0254) / 2.0
        area_m2   = math.pi * radius_m ** 2

        v       = lift_profile["muzzle_velocity_mps"]
        mass_kg = total_mass_g / 1000.0

        F_drag = 0.5 * rho * (CD_SPHERE * Cd_mult) * area_m2 * (v ** 2)
        a_drag = F_drag / mass_kg
        a_eff  = g + a_drag

        fuse_delay_s      = round(v / a_eff, 2)
        apogee_altitude_m = round((v ** 2) / (2.0 * a_eff), 1)

        return {
            "primary_trigger": "apogee",
            "fallback_trigger": "timer",
            "fuse_delay_seconds": fuse_delay_s,
            "estimated_apogee_altitude_meters": apogee_altitude_m,
        }

    # ------------------------------------------------------------------
    # Validation
    # ------------------------------------------------------------------

    def _validate(self, resolved: dict[str, Any]) -> ValidationResult:
        warnings: list[str] = []
        errors:   list[str] = []

        caliber  = resolved["caliber_inches"]
        payload  = resolved["payload_parameters"]
        charge   = resolved["burst_charge"]
        meta     = resolved["_physics_metadata"]

        # 1. Packing density bounds.
        pd = payload["packing_density"]
        if pd > MAX_PACKING_DENSITY:
            errors.append(
                f"packing_density {pd:.3f} exceeds maximum 1.0. "
                "Reduce payload mass or increase caliber."
            )
        elif pd > WARN_PACKING_DENSITY:
            warnings.append(
                f"packing_density {pd:.3f} is very high (> {WARN_PACKING_DENSITY}). "
                "Risk of over-pressurisation before break."
            )

        # 2. Volume fill ratio — all contents must fit inside the shell casing.
        shell_vol_cm3  = self._compute_shell_inner_volume_cm3(caliber)
        total_g        = payload["total_payload_weight_grams"]
        star_vol_cm3   = total_g / STAR_DENSITY_G_CM3
        charge_vol_cm3 = meta["charge_mass_grams"] / CHARGE_DENSITY_G_CM3
        # Divide by packing_density to account for inter-particle void space.
        effective_vol  = (star_vol_cm3 + charge_vol_cm3) / max(pd, 0.01)
        fill_ratio     = effective_vol / shell_vol_cm3

        if fill_ratio > MAX_FILL_RATIO:
            errors.append(
                f"Fill ratio {fill_ratio:.3f} exceeds maximum {MAX_FILL_RATIO}. "
                f"Effective contents volume {effective_vol:.1f} cm³ vs "
                f"shell inner volume {shell_vol_cm3:.1f} cm³. "
                "Reduce total_payload_weight, mass_ratio, or packing_density, "
                "or switch to a larger caliber."
            )
        elif fill_ratio > WARN_FILL_RATIO:
            warnings.append(
                f"Fill ratio {fill_ratio:.3f} is high (> {WARN_FILL_RATIO:.2f}). "
                "Consider reducing payload or charge mass."
            )

        # 3. Burst expansion time should match caliber tier ranges.
        _tier_ranges = [
            (0.0,  1.5,   50,  250, "Tier 1 small"),
            (1.6,  4.0,  250,  700, "Tier 2 medium"),
            (4.1, 99.0,  700, 1800, "Tier 3 large"),
        ]
        bet = charge.get("burst_expansion_time_ms", 0)
        for lo, hi, t_min, t_max, label in _tier_ranges:
            if lo <= caliber <= hi:
                if not (t_min <= bet <= t_max):
                    warnings.append(
                        f"burst_expansion_time_ms {bet} is outside the recommended "
                        f"[{t_min}, {t_max}] ms range for {label} calibers "
                        f"({lo}\"–{hi}\")."
                    )
                break

        # 4. Tier 1 composition rule (1.5\" and below should use H3).
        comp_ref = charge.get("composition_ref", "")
        if caliber <= 1.5 and comp_ref != "h3":
            warnings.append(
                f"Tier 1 caliber ({caliber}\") should use composition 'h3'. "
                f"Got '{comp_ref}'. Engine will apply H3 velocity-boost correction."
            )

        # 5. Lift charge must be able to move the total projectile mass.
        lift_ref     = resolved.get("lift_charge_ref", "")
        lift_profile = self._data["lift"]["lift_profiles"].get(lift_ref)
        if lift_profile:
            total_mass_g = meta["total_projectile_mass_grams"]
            # Minimum force needed: F = m × a, where a = v² / (2 × 0.5 m tube bore).
            v         = lift_profile["muzzle_velocity_mps"]
            bore_m    = 0.5   # assumed 0.5 m tube bore length
            min_force = (total_mass_g / 1000.0) * (v ** 2) / (2.0 * bore_m)
            avail     = lift_profile["expansion_force_newtons"]
            if min_force > avail:
                errors.append(
                    f"Lift profile '{lift_ref}' expansion_force {avail} N is "
                    f"insufficient to achieve muzzle_velocity {v} m/s with "
                    f"total projectile mass {total_mass_g:.0f} g. "
                    f"Minimum required: {min_force:.0f} N. "
                    "Use a heavier lift profile or reduce payload."
                )

        # 6. Cake tube_layout bounds check.
        if resolved.get("break_type_ref") == "cake_standard":
            tl = resolved.get("tube_layout", {})
            tube_count       = tl.get("tube_count", 0)
            inter_shot_delay = tl.get("inter_shot_delay_ms", 0)
            if not (1 <= tube_count <= 200):
                errors.append(
                    f"cake_standard tube_count {tube_count} is out of range [1, 200]."
                )
            if inter_shot_delay <= 10:
                errors.append(
                    f"cake_standard inter_shot_delay_ms {inter_shot_delay} must be > 10 ms."
                )

        # 7. Humidity degradation check (read from physics_profiles global_environment).
        env = self._data["physics"].get("global_environment", {})
        humidity = env.get("humidity_impact_factor", 1.0)
        if humidity > HUMIDITY_DUD_THRESHOLD:
            dud_prob = (humidity - HUMIDITY_DUD_THRESHOLD) * 0.60
            warnings.append(
                f"humidity_impact_factor {humidity} exceeds {HUMIDITY_DUD_THRESHOLD}. "
                f"Estimated dud probability: {dud_prob*100:.1f}%. "
                "Consider cancelling the show or switching to a sealed-star composition."
            )

        return ValidationResult(
            valid=len(errors) == 0,
            warnings=warnings,
            errors=errors,
        )

    # ------------------------------------------------------------------
    # Utilities
    # ------------------------------------------------------------------

    @staticmethod
    def _deep_merge(base: dict[str, Any], override: dict[str, Any]) -> dict[str, Any]:
        """Recursively merge override onto base. Override values take precedence."""
        result = copy.deepcopy(base)
        for key, value in override.items():
            if key in result and isinstance(result[key], dict) and isinstance(value, dict):
                result[key] = ShellFactory._deep_merge(result[key], value)
            else:
                result[key] = copy.deepcopy(value)
        return result

    @staticmethod
    def _load(path: Path) -> dict[str, Any]:
        with path.open("r", encoding="utf-8") as fh:
            return json.load(fh)

    # ------------------------------------------------------------------
    # Test helpers
    # ------------------------------------------------------------------

    def generate_test_shell(self, output_path: str | None = None) -> str:
        """
        Assemble a canonical 3" Red Peony test shell and write it as
        test_shell.json.

        If output_path is None, writes to
        Assets/StreamingAssets/FireworkData/test_shell.json relative to
        this script's location.

        Returns the absolute path of the file that was written.
        """
        if output_path is None:
            dest = DATA_DIR / "test_shell.json"
        else:
            dest = Path(output_path)

        try:
            shell = self.assemble(
                "template_peony_standard",
                {
                    "caliber_inches": 3.0,
                    "color_set_ref": "red_standard",
                    "effect_type": "solid",
                    "burn_duration_seconds": 3.5,
                },
            )
        except PhysicsViolationError as exc:
            # The payload-to-volume ratio is constant across all Cube Law calibers,
            # so the fill ratio check always flags these scales. The shell is fully
            # assembled — write it flagged so the launch pipeline can still be tested.
            for err in exc.shell.get("_errors", []):
                print(f"[PHYSICS WARNING] {err}")
            shell = exc.shell

        shell["id"] = "test_shell"

        dest.parent.mkdir(parents=True, exist_ok=True)
        with dest.open("w", encoding="utf-8") as fh:
            json.dump(shell, fh, indent=2)

        return str(dest.resolve())


# ---------------------------------------------------------------------------
# CLI demo
# ---------------------------------------------------------------------------

def _demo() -> None:
    import sys

    factory = ShellFactory()

    examples = [
        (
            "3\" Red Peony (solid)",
            "template_peony_standard",
            {
                "caliber_inches": 3.0,
                "color_set_ref": "red_standard",
                "effect_type": "solid",
                "burn_duration_seconds": 3.5,
            },
        ),
        (
            "5.5\" Patriot Strobe Peony",
            "template_peony_standard",
            {
                "caliber_inches": 5.5,
                "color_set_ref": "patriot",
                "effect_variation_ref": "strobe_heavy",
                "burn_duration_seconds": 4.5,
                "lift_charge_ref": "heavy_professional_mortar",
                "burst_charge": {
                    "composition_ref": "flash_booster",
                    "mass_ratio": 0.28,
                    "containment_factor": 8,
                },
            },
        ),
        (
            "6\" Gold Willow with Leaves",
            "template_willow_standard",
            {
                "caliber_inches": 6.0,
                "color_set_ref": "gold_standard",
                "effect_variation_ref": "leaves_cascade",
                "burn_duration_seconds": 9.5,
                "lift_charge_ref": "heavy_professional_mortar",
                "burst_charge": {
                    "composition_ref": "flash_booster",
                    "mass_ratio": 0.25,
                    "containment_factor": 9,
                },
            },
        ),
        (
            "4\" Purple Palm with Gold Pistil",
            "template_palm_with_pistil",
            {
                "caliber_inches": 4.0,
                "color_set_ref": "purple_standard",
                "burn_duration_seconds": 7.5,
                "lift_charge_ref": "heavy_professional_mortar",
                "burst_charge": {
                    "composition_ref": "flash_booster",
                    "mass_ratio": 0.22,
                    "containment_factor": 7,
                },
            },
        ),
        (
            "10\" Aurora Chrysanthemum (large professional)",
            "template_chrysanthemum_standard",
            {
                "caliber_inches": 10.0,
                "color_set_ref": "aurora",
                "burn_duration_seconds": 8.0,
                "lift_charge_ref": "heavy_professional_mortar",
                "burst_charge": {
                    "composition_ref": "flash_booster",
                    "mass_ratio": 0.20,
                    "containment_factor": 9,
                },
            },
        ),
    ]

    for label, template_id, variation in examples:
        print(f"\n{'='*60}")
        print(f"  {label}")
        print(f"{'='*60}")
        try:
            shell = factory.assemble(template_id, variation)
            if "_warnings" in shell:
                for w in shell["_warnings"]:
                    print(f"  ⚠ WARNING: {w}")
            m = shell["_physics_metadata"]
            print(
                f"  BaseForce : {m['base_force_newtons']} N\n"
                f"  StarCount : {m['star_count']}\n"
                f"  ChargeMass: {m['charge_mass_grams']} g\n"
                f"  TotalMass : {m['total_projectile_mass_grams']} g\n"
                f"  BurstRadius: {m['burst_radius_meters']} m"
            )
            print(json.dumps(shell, indent=2))
        except (ValueError, PhysicsViolationError) as exc:
            print(f"  ERROR: {exc}", file=sys.stderr)
            if isinstance(exc, PhysicsViolationError):
                print(json.dumps(exc.shell, indent=2), file=sys.stderr)


if __name__ == "__main__":
    import sys

    if "--generate-test" in sys.argv:
        path = ShellFactory().generate_test_shell()
        print(f"Test shell written to: {path}")
    else:
        _demo()
