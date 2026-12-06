using System.Numerics;
using Maple2.Model.Error;

namespace Maple2.Model.Validators;

// RequestCube 30, the home summon (UIHomeSummonDialog::Summon @0x141299be0, unit_141299650_uihomesummondialog.cpp:124):
// the cube's id string (CFunctionCubeObject::OpenHomeSummon @0x141228340, functioncubeobject.cpp:1084) and the typed
// name. The only answer the client reads for it is ResponseCube 0x47 (CSceneStateGame::OnResponseCube,
// scenestategame.cpp:10367), whose notices name the checks: 1 or 2 the cube is not placed, 3 the sender is too far
// to operate it, 4 the named character is not in the indoor space.
public static class HomeSummonRules {
    // Server rule: the reach of the cube, the one of an object whose interactionDistance is not loaded.
    public const float Reach = InteractRules.OtherReach;

    public static FunctionCubeError Check(bool cubePlaced, Vector3 sender, Vector3 cube, bool targetIndoor) {
        if (!cubePlaced) {
            return FunctionCubeError.s_function_cube_error_invalid_cube;
        }
        if (!InteractRules.InReach(sender, cube, Reach)) {
            return FunctionCubeError.s_function_cube_error_invalid_pos;
        }
        return targetIndoor ? FunctionCubeError.ok : FunctionCubeError.s_function_cube_error_invalid_summon_user;
    }
}
