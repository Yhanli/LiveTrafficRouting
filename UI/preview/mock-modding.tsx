// Browser preview only: a stand-in for the game's "cs2/modding". getModule returns a stand-in for the game's
// InputActionConsumer that calls the "Back" action on the Esc key, so Esc can be tried in the preview.
import { ReactNode, useEffect, useRef } from "react";

const InputActionConsumer = ({ actions, disabled, children }: { actions: Record<string, () => void>; disabled?: boolean; ignoreFocusState?: boolean; children?: ReactNode }) => {
    const ref = useRef({ actions, disabled });
    ref.current = { actions, disabled };
    useEffect(() => {
        const onKey = (e: KeyboardEvent) => {
            if (e.key !== "Escape" || ref.current.disabled) return;
            ref.current.actions["Back"]?.();
        };
        document.addEventListener("keydown", onKey);
        return () => document.removeEventListener("keydown", onKey);
    }, []);
    return <>{children}</>;
};

export function getModule(modulePath: string, exportName: string): any {
    if (modulePath === "game-ui/common/input-events/input-action-consumer.tsx" && exportName === "InputActionConsumer") return InputActionConsumer;
    return undefined;
}
