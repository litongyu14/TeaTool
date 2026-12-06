import javax.swing.*;
import javax.swing.border.EmptyBorder;
import javax.swing.plaf.basic.BasicComboBoxUI;
import javax.swing.plaf.basic.BasicScrollBarUI;
import java.awt.*;
import java.awt.geom.RoundRectangle2D;
import java.nio.file.Files;
import java.nio.file.Path;

/** 扁平主题：统一配色、字体与自绘控件，支持深色 / 明亮两种模式。 */
final class Theme {
    static Color BG;
    static Color HEADER;
    static Color HEADER_TOP;
    static Color CARD;
    static Color CARD_ALT;
    static Color BORDER;
    static Color TEXT;
    static Color MUTED;
    static Color ACCENT;
    static Color ACCENT_DARK;
    static Color ACCENT_2;
    static Color OK;
    static Color WARN;
    static Color ERR;
    static Color SELECT;
    static Color LOG_BG;
    static Color FIELD_DISABLED;
    static Color PLACEHOLDER;
    static Color SCROLL_THUMB;
    static Color PROGRESS_TRACK;
    static Color CHECK_BG;
    static Color CHECK_DISABLED_BG;
    static Color CHECK_DISABLED_LINE;
    static Color CANCEL_BASE;
    static Color SHADOW;

    /** 浅色背景上使用的深色文字。 */
    static final Color INK = new Color(0x1F2430);

    static Font FONT;
    static Font FONT_SMALL;
    static Font FONT_BOLD;
    static Font FONT_H1;
    static Font FONT_TITLE;
    static Font FONT_NUM;
    static Font MONO;

    /** 是否成功加载了随程序分发的 OPPO Sans。 */
    static boolean FONT_CUSTOM = false;

    private static boolean light = false;

    static {
        applyPalette(false);
        applyDefaultFonts();
    }

    private Theme() {}

    static boolean light() {
        return light;
    }

    static void setLight(boolean value) {
        light = value;
        applyPalette(value);
    }

    private static void applyPalette(boolean value) {
        if (value) {
            BG = new Color(0xF5F3EF);
            HEADER = new Color(0xFFFFFF);
            HEADER_TOP = new Color(0xFFFFFF);
            CARD = new Color(0xFFFFFF);
            CARD_ALT = new Color(0xF0F1F4);
            BORDER = new Color(0xDCE0E7);
            TEXT = new Color(0x1F2430);
            MUTED = new Color(0x6B7280);
            ACCENT = new Color(0xF97316);
            ACCENT_DARK = new Color(0xEA580C);
            ACCENT_2 = new Color(0xF59E0B);
            OK = new Color(0x16A34A);
            WARN = new Color(0xB45309);
            ERR = new Color(0xDC2626);
            SELECT = new Color(0xFFE7D2);
            LOG_BG = new Color(0xFCFBF8);
            FIELD_DISABLED = new Color(0xECEEF2);
            PLACEHOLDER = new Color(0x9CA3AF);
            SCROLL_THUMB = new Color(0xC7CBD3);
            PROGRESS_TRACK = new Color(0xE8E4DE);
            CHECK_BG = new Color(0xFFFFFF);
            CHECK_DISABLED_BG = new Color(0xEFF1F4);
            CHECK_DISABLED_LINE = new Color(0xD3D7DE);
            CANCEL_BASE = new Color(0xE8EAEE);
            SHADOW = new Color(15, 23, 42, 20);
        } else {
            BG = new Color(0x0B0E15);
            HEADER = new Color(0x11141C);
            HEADER_TOP = new Color(0x1C1710);
            CARD = new Color(0x171A23);
            CARD_ALT = new Color(0x1E222C);
            BORDER = new Color(0x2C313D);
            TEXT = new Color(0xF2EFEA);
            MUTED = new Color(0x9FA6B2);
            ACCENT = new Color(0xFFA94D);
            ACCENT_DARK = new Color(0xF97316);
            ACCENT_2 = new Color(0xFBBF24);
            OK = new Color(0x4ADE80);
            WARN = new Color(0xFACC15);
            ERR = new Color(0xFB7185);
            SELECT = new Color(0x3A2A17);
            LOG_BG = new Color(0x0A0C11);
            FIELD_DISABLED = new Color(0x161A22);
            PLACEHOLDER = new Color(0x8A857C);
            SCROLL_THUMB = new Color(0x4A3E2E);
            PROGRESS_TRACK = new Color(0x2A2419);
            CHECK_BG = new Color(0x1A1E26);
            CHECK_DISABLED_BG = new Color(0x1C1F26);
            CHECK_DISABLED_LINE = new Color(0x3A342C);
            CANCEL_BASE = new Color(0x3A342C);
            SHADOW = new Color(0, 0, 0, 55);
        }
    }

    private static void applyDefaultFonts() {
        FONT = new Font("Microsoft YaHei UI", Font.PLAIN, 13);
        FONT_SMALL = new Font("Microsoft YaHei UI", Font.PLAIN, 12);
        FONT_BOLD = new Font("Microsoft YaHei UI", Font.BOLD, 13);
        FONT_H1 = new Font("Microsoft YaHei UI", Font.BOLD, 15);
        FONT_TITLE = new Font("Microsoft YaHei UI", Font.BOLD, 22);
        FONT_NUM = new Font("Segoe UI", Font.BOLD, 22);
        MONO = new Font("Consolas", Font.PLAIN, 12);
    }

    /**
     * 加载随程序分发的字体：优先 fonts/OPPO Sans 4.0.ttf，
     * 找不到时回退到系统中文字体，保证界面仍可正常使用。
     */
    static void loadFonts(Path appDir) {
        if (appDir == null) return;
        Path[] candidates = {
                appDir.resolve("fonts").resolve("OPPO Sans 4.0.ttf"),
                appDir.resolve("fonts").resolve("OPPOSans4.0.ttf"),
                appDir.resolve("OPPO Sans 4.0.ttf")
        };
        Font base = null;
        for (Path candidate : candidates) {
            try {
                if (!Files.isRegularFile(candidate)) continue;
                base = Font.createFont(Font.TRUETYPE_FONT, candidate.toFile());
                GraphicsEnvironment.getLocalGraphicsEnvironment().registerFont(base);
                break;
            } catch (Exception ignored) {
                // 尝试下一个候选路径
            }
        }
        if (base == null) return;
        FONT_CUSTOM = true;
        FONT = base.deriveFont(Font.PLAIN, 13f);
        FONT_SMALL = base.deriveFont(Font.PLAIN, 12f);
        FONT_BOLD = base.deriveFont(Font.BOLD, 13f);
        FONT_H1 = base.deriveFont(Font.BOLD, 15f);
        FONT_TITLE = base.deriveFont(Font.BOLD, 22f);
        FONT_NUM = base.deriveFont(Font.BOLD, 22f);
        MONO = base.deriveFont(Font.PLAIN, 12f);
    }

    /** 根据底色亮度选择黑或白文字，保证浅色模式下按钮可读。 */
    static Color contrast(Color background) {
        if (background == null) return Color.WHITE;
        double luminance = (0.299 * background.getRed()
                + 0.587 * background.getGreen()
                + 0.114 * background.getBlue()) / 255.0;
        return luminance > 0.62 ? INK : Color.WHITE;
    }

    static JLabel label(String text, Color color, Font font) {
        JLabel label = new JLabel(text);
        label.setForeground(color);
        label.setFont(font);
        return label;
    }

    static void styleScroll(JScrollPane pane) {
        pane.setBorder(null);
        pane.setOpaque(false);
        pane.getViewport().setOpaque(false);
        pane.getVerticalScrollBar().setUI(new BasicScrollBarUI() {
            @Override protected JButton createDecreaseButton(int orientation) { return zero(); }
            @Override protected JButton createIncreaseButton(int orientation) { return zero(); }
            private JButton zero() {
                JButton b = new JButton();
                Dimension d = new Dimension(0, 0);
                b.setPreferredSize(d);
                b.setMinimumSize(d);
                b.setMaximumSize(d);
                return b;
            }
            @Override protected void paintTrack(Graphics g, JComponent c, Rectangle r) {
                g.setColor(Theme.CARD);
                g.fillRect(r.x, r.y, r.width, r.height);
            }
            @Override protected void paintThumb(Graphics g, JComponent c, Rectangle r) {
                if (r.isEmpty() || !c.isEnabled()) return;
                Graphics2D g2 = (Graphics2D) g.create();
                g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
                g2.setColor(Theme.SCROLL_THUMB);
                g2.fillRoundRect(r.x + 2, r.y + 2, Math.max(4, r.width - 4),
                        Math.max(4, r.height - 4), 6, 6);
                g2.dispose();
            }
        });
        pane.getVerticalScrollBar().setUnitIncrement(18);
    }
}

/** 圆角卡片，带轻微阴影与描边。 */
class RoundPanel extends JPanel {
    private final int radius;

    RoundPanel(LayoutManager layout, int radius) {
        super(layout);
        this.radius = radius;
        setOpaque(false);
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        g2.setColor(Theme.SHADOW);
        g2.fillRoundRect(3, 4, Math.max(0, getWidth() - 7), Math.max(0, getHeight() - 7), radius, radius);
        g2.setColor(Theme.CARD);
        g2.fillRoundRect(0, 0, Math.max(0, getWidth() - 5), Math.max(0, getHeight() - 5), radius, radius);
        g2.setColor(Theme.BORDER);
        g2.drawRoundRect(0, 0, Math.max(0, getWidth() - 6), Math.max(0, getHeight() - 6), radius, radius);
        g2.dispose();
        super.paintComponent(g);
    }
}

/** 顶部标题栏：深色渐变 + 底边高光。 */
class HeaderPanel extends JPanel {
    HeaderPanel(LayoutManager layout) {
        super(layout);
        setOpaque(false);
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_RENDERING, RenderingHints.VALUE_RENDER_QUALITY);
        g2.setPaint(new GradientPaint(0, 0, Theme.HEADER_TOP, 0, getHeight(), Theme.HEADER));
        g2.fillRect(0, 0, getWidth(), getHeight());
        if (getHeight() >= 2) {
            g2.setPaint(new GradientPaint(0, getHeight() - 2, Theme.ACCENT_DARK,
                    getWidth(), getHeight() - 2, Theme.ACCENT_2));
            g2.fillRect(0, getHeight() - 2, getWidth(), 2);
        }
        g2.dispose();
        super.paintComponent(g);
    }
}

/** 宽度跟随视口的滚动面板，避免内容把整列撑宽。 */
class ScrollablePanel extends JPanel implements Scrollable {
    ScrollablePanel(LayoutManager layout) {
        super(layout);
    }

    @Override public Dimension getPreferredScrollableViewportSize() {
        return getPreferredSize();
    }

    @Override public int getScrollableUnitIncrement(Rectangle visibleRect,
            int orientation, int direction) {
        return 18;
    }

    @Override public int getScrollableBlockIncrement(Rectangle visibleRect,
            int orientation, int direction) {
        return 120;
    }

    @Override public boolean getScrollableTracksViewportWidth() {
        return true;
    }

    @Override public boolean getScrollableTracksViewportHeight() {
        return false;
    }
}

/** 扁平按钮：圆角、悬停/按下变色、禁用半透明。 */
class FlatButton extends JButton {
    private Color base;
    private Color gradientStart;
    private Color gradientEnd;

    FlatButton(String text, Color base) {
        super(text);
        this.base = base;
        setForeground(Theme.contrast(base));
        setFont(Theme.FONT_BOLD);
        setContentAreaFilled(false);
        setBorderPainted(false);
        setFocusPainted(false);
        setOpaque(false);
        setCursor(new Cursor(Cursor.HAND_CURSOR));
        setBorder(new EmptyBorder(8, 16, 8, 16));
    }

    void setBase(Color color) {
        this.base = color;
        this.gradientStart = null;
        this.gradientEnd = null;
        setForeground(Theme.contrast(color));
        repaint();
    }

    void setGradient(Color start, Color end) {
        this.gradientStart = start;
        this.gradientEnd = end;
        setForeground(Theme.contrast(start));
        repaint();
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        if (gradientStart != null && gradientEnd != null) {
            Color start = gradientStart;
            Color end = gradientEnd;
            if (!isEnabled()) {
                start = fade(start);
                end = fade(end);
            } else if (getModel().isPressed()) {
                start = start.darker();
                end = end.darker();
            } else if (getModel().isRollover()) {
                start = start.brighter();
                end = end.brighter();
            }
            g2.setPaint(new GradientPaint(0, 0, start, getWidth(), getHeight(), end));
        } else {
            Color fill;
            if (!isEnabled()) {
                fill = fade(base);
            } else if (getModel().isPressed()) {
                fill = base.darker();
            } else if (getModel().isRollover()) {
                fill = base.brighter();
            } else {
                fill = base;
            }
            g2.setColor(fill);
        }
        g2.fill(new RoundRectangle2D.Float(0, 0, getWidth(), getHeight(), 12, 12));
        g2.dispose();
        super.paintComponent(g);
    }

    private static Color fade(Color color) {
        return new Color(color.getRed(), color.getGreen(), color.getBlue(), 70);
    }
}

/** 圆角输入框，支持空值占位提示。 */
class FlatField extends JTextField {
    private String placeholder = "";

    FlatField() {
        setOpaque(false);
        setForeground(Theme.TEXT);
        setCaretColor(Theme.ACCENT);
        setFont(Theme.FONT);
        setBorder(new EmptyBorder(7, 11, 7, 11));
        setSelectionColor(Theme.SELECT);
        setSelectedTextColor(Theme.TEXT);
    }

    void setPlaceholder(String text) {
        this.placeholder = text == null ? "" : text;
        repaint();
    }

    @Override protected void paintComponent(Graphics g) {
        paintFieldBackground(this, g);
        super.paintComponent(g);
        if (getText().isEmpty() && !isFocusOwner()) {
            paintPlaceholder(g, this, placeholder);
        }
    }

    static void paintPlaceholder(Graphics g, JComponent field, String hint) {
        if (hint == null || hint.isEmpty()) return;
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_TEXT_ANTIALIASING,
                RenderingHints.VALUE_TEXT_ANTIALIAS_ON);
        g2.setColor(Theme.PLACEHOLDER);
        g2.setFont(field.getFont());
        FontMetrics fm = g2.getFontMetrics();
        Insets insets = field.getInsets();
        int y = (field.getHeight() - fm.getHeight()) / 2 + fm.getAscent();
        g2.drawString(hint, insets.left, y);
        g2.dispose();
    }

    static void paintFieldBackground(JComponent field, Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        g2.setColor(field.isEnabled() ? Theme.CARD_ALT : Theme.FIELD_DISABLED);
        g2.fillRoundRect(0, 0, field.getWidth() - 1, field.getHeight() - 1, 10, 10);
        g2.setColor(field.hasFocus() ? Theme.ACCENT : Theme.BORDER);
        g2.drawRoundRect(0, 0, field.getWidth() - 1, field.getHeight() - 1, 10, 10);
        g2.dispose();
    }
}

/** 密码输入框，样式与 FlatField 一致。 */
class FlatPasswordField extends JPasswordField {
    private String placeholder = "";

    FlatPasswordField() {
        setOpaque(false);
        setForeground(Theme.TEXT);
        setCaretColor(Theme.ACCENT);
        setFont(Theme.FONT);
        setBorder(new EmptyBorder(7, 11, 7, 11));
        setSelectionColor(Theme.SELECT);
        setSelectedTextColor(Color.WHITE);
        setEchoChar('\u25CF');
        setSelectedTextColor(Theme.TEXT);
    }

    void setPlaceholder(String text) {
        this.placeholder = text == null ? "" : text;
        repaint();
    }

    @Override protected void paintComponent(Graphics g) {
        FlatField.paintFieldBackground(this, g);
        super.paintComponent(g);
        if (getPassword().length == 0 && !isFocusOwner()) {
            FlatField.paintPlaceholder(g, this, placeholder);
        }
    }
}

/** 深色复选框：自绘圆角方框与勾选标记。 */
class FlatCheckBox extends JCheckBox {
    FlatCheckBox(String text) {
        super(text);
        setOpaque(false);
        setForeground(Theme.TEXT);
        setFont(Theme.FONT_SMALL);
        setFocusPainted(false);
        setCursor(new Cursor(Cursor.HAND_CURSOR));
        setIconTextGap(7);
        setBorder(new EmptyBorder(2, 0, 2, 0));
        setIcon(new BoxIcon(false));
        setSelectedIcon(new BoxIcon(true));
    }

    private static final class BoxIcon implements Icon {
        private final boolean checked;

        BoxIcon(boolean checked) {
            this.checked = checked;
        }

        @Override public int getIconWidth() {
            return 15;
        }

        @Override public int getIconHeight() {
            return 15;
        }

        @Override public void paintIcon(Component c, Graphics g, int x, int y) {
            Graphics2D g2 = (Graphics2D) g.create();
            g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING,
                    RenderingHints.VALUE_ANTIALIAS_ON);
            boolean enabled = c.isEnabled();
            Color fill = checked ? Theme.ACCENT : Theme.CHECK_BG;
            Color line = checked ? Theme.ACCENT : Theme.BORDER;
            if (!enabled) {
                fill = Theme.CHECK_DISABLED_BG;
                line = Theme.CHECK_DISABLED_LINE;
            }
            g2.setColor(fill);
            g2.fillRoundRect(x, y + 1, 14, 14, 5, 5);
            g2.setColor(line);
            g2.drawRoundRect(x, y + 1, 14, 14, 5, 5);
            if (checked) {
                g2.setColor(enabled ? Color.WHITE : Theme.MUTED);
                g2.setStroke(new BasicStroke(1.9f, BasicStroke.CAP_ROUND,
                        BasicStroke.JOIN_ROUND));
                g2.drawPolyline(new int[]{x + 3, x + 6, x + 11},
                        new int[]{y + 8, y + 11, y + 5}, 3);
            }
            g2.dispose();
        }
    }
}

/** 深色下拉框。 */
class FlatCombo extends JComboBox<String> {
    FlatCombo() {
        setFont(Theme.FONT);
        setForeground(Theme.TEXT);
        setBackground(Theme.CARD_ALT);
        setBorder(new EmptyBorder(3, 8, 3, 6));
        setFocusable(false);
        setUI(new BasicComboBoxUI() {
            @Override protected JButton createArrowButton() {
                JButton button = new JButton() {
                    @Override protected void paintComponent(Graphics g) {
                        Graphics2D g2 = (Graphics2D) g.create();
                        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING,
                                RenderingHints.VALUE_ANTIALIAS_ON);
                        g2.setColor(Theme.MUTED);
                        int w = 8;
                        int h = 5;
                        int x = (getWidth() - w) / 2;
                        int y = (getHeight() - h) / 2;
                        g2.fillPolygon(new int[]{x, x + w, x + w / 2},
                                new int[]{y, y, y + h}, 3);
                        g2.dispose();
                    }
                };
                button.setBorderPainted(false);
                button.setContentAreaFilled(false);
                button.setFocusPainted(false);
                button.setPreferredSize(new Dimension(22, 18));
                return button;
            }

            @Override public void paintCurrentValue(Graphics g, Rectangle bounds,
                    boolean hasFocus) {
                ListCellRenderer<Object> renderer = comboBox.getRenderer();
                Component component = renderer.getListCellRendererComponent(
                        listBox, comboBox.getSelectedItem(), -1, false, false);
                if (component instanceof JComponent) {
                    ((JComponent) component).setOpaque(true);
                }
                component.setFont(comboBox.getFont());
                component.setBackground(Theme.CARD_ALT);
                component.setForeground(Theme.TEXT);
                g.setColor(Theme.CARD_ALT);
                g.fillRect(bounds.x, bounds.y, bounds.width, bounds.height);
                component.setBounds(bounds);
                component.paint(g);
            }
        });
        setRenderer(new DefaultListCellRenderer() {
            @Override public Component getListCellRendererComponent(JList<?> list, Object value,
                    int index, boolean selected, boolean focus) {
                JLabel label = (JLabel) super.getListCellRendererComponent(
                        list, value, index, selected, focus);
                label.setBorder(new EmptyBorder(6, 8, 6, 8));
                label.setFont(Theme.FONT);
                label.setBackground(selected ? Theme.ACCENT_DARK : Theme.CARD_ALT);
                label.setForeground(selected ? Color.WHITE : Theme.TEXT);
                return label;
            }
        });
    }
}

/** 深色数字输入框，替换默认的浅色 Spinner。 */
class FlatSpinner extends JSpinner {
    FlatSpinner(SpinnerModel model) {
        super(model);
        setFont(Theme.FONT);
        setOpaque(false);
        setBackground(Theme.CARD_ALT);
        setBorder(javax.swing.BorderFactory.createLineBorder(Theme.BORDER, 1, true));
        setUI(new javax.swing.plaf.basic.BasicSpinnerUI() {
            @Override protected Component createNextButton() {
                return styleArrow(super.createNextButton());
            }

            @Override protected Component createPreviousButton() {
                return styleArrow(super.createPreviousButton());
            }
        });
        if (getEditor() instanceof DefaultEditor) {
            JTextField field = ((DefaultEditor) getEditor()).getTextField();
            field.setBackground(Theme.CARD_ALT);
            field.setForeground(Theme.TEXT);
            field.setCaretColor(Theme.ACCENT);
            field.setFont(Theme.FONT);
            field.setBorder(new EmptyBorder(4, 8, 4, 8));
        }
    }

    private static Component styleArrow(Component component) {
        if (component instanceof JButton) {
            JButton button = (JButton) component;
            button.setOpaque(true);
            button.setBackground(Theme.CARD_ALT);
            button.setForeground(Theme.MUTED);
            button.setBorder(new EmptyBorder(0, 0, 0, 0));
            button.setPreferredSize(new Dimension(18, 16));
        }
        return component;
    }
}

/** 扁平进度条。 */
class FlatProgress extends JComponent {
    private int done;
    private int total;

    FlatProgress() {
        setPreferredSize(new Dimension(200, 10));
        setMinimumSize(new Dimension(80, 10));
    }

    void setProgress(int done, int total) {
        this.done = done;
        this.total = total;
        repaint();
    }

    int getDone() {
        return done;
    }

    int getTotal() {
        return total;
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        int w = getWidth();
        int h = getHeight();
        g2.setColor(Theme.PROGRESS_TRACK);
        g2.fillRoundRect(0, 0, w, h, h, h);
        if (total > 0) {
            int width = (int) Math.round(w * Math.min(1.0, (double) done / total));
            if (width > 0) {
                g2.setPaint(new GradientPaint(0, 0, Theme.ACCENT_DARK,
                        Math.max(width, 1), 0, Theme.ACCENT_2));
                g2.fillRoundRect(0, 0, Math.max(width, h), h, h, h);
            }
        }
        g2.dispose();
    }
}

/** 统计卡片：标题前带彩色圆点，数值跟随主题色。 */
class StatCard extends RoundPanel {
    private final JLabel valueLabel;
    private final DotIcon dot;

    StatCard(String title) {
        super(new BorderLayout(), 14);
        setBorder(new EmptyBorder(10, 14, 10, 14));
        dot = new DotIcon(Theme.ACCENT);
        JPanel head = new JPanel(new FlowLayout(FlowLayout.LEFT, 6, 0));
        head.setOpaque(false);
        head.add(new JLabel(dot));
        head.add(Theme.label(title, Theme.MUTED, Theme.FONT_SMALL));
        add(head, BorderLayout.NORTH);
        valueLabel = Theme.label("0", Theme.TEXT, Theme.FONT_NUM);
        add(valueLabel, BorderLayout.CENTER);
    }

    void setValue(int value) {
        valueLabel.setText(String.valueOf(value));
    }

    int getValue() {
        try {
            return Integer.parseInt(valueLabel.getText());
        } catch (Exception ignored) {
            return 0;
        }
    }

    void setAccent(Color color) {
        valueLabel.setForeground(color);
        dot.color = color;
        repaint();
    }

    private static final class DotIcon implements Icon {
        Color color;

        DotIcon(Color color) {
            this.color = color;
        }

        @Override public int getIconWidth() {
            return 8;
        }

        @Override public int getIconHeight() {
            return 8;
        }

        @Override public void paintIcon(Component c, Graphics g, int x, int y) {
            Graphics2D g2 = (Graphics2D) g.create();
            g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING,
                    RenderingHints.VALUE_ANTIALIAS_ON);
            g2.setColor(color);
            g2.fillOval(x, y + 1, 7, 7);
            g2.dispose();
        }
    }
}
